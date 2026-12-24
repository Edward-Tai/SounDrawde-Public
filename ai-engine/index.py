"""聲淵 AI 索引建置與維護器（CLAP2-Large + GLAP + Dasheng 三模型對齊）：
  1. --backfill clap2 --out index_full   依既有 glap/paths.json 補建 CLAP2-Large 向量（支援斷點續跑）
  2. --update --out index_full           增量掃描音效庫新增 / 修改 / 移除，三模型同步更新；
                                         還沒有索引時（僅限聲淵管理模式）從零建立，可中斷後接續
"""
import argparse
import gc
import json
import os
import shutil
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import numpy as np
import torch

from engine_core import (
    ALL_MODELS,
    APP_MODE,
    AUDIO_EXTS,
    HERE,
    LIBRARIES,
    Clap2Model,
    DashengModel,
    GlapModel,
    l2_normalize,
    limit_gpu_memory,
    audio_ext,
    explain_no_clips,
    load_audio_clips_multi_sr,
    load_audio_region_multi_sr,
    parse_clip_id,
    prefix_of,
    to_full_path,
)

SHARD = 2000
UPDATE_SHARD = 256      # 增量／首次建立每批音檔數：小批次才能常回報進度，中斷也只損失一批
MINI_BATCH = 64
STATS_FILE = "file_stats.json"
PENDING_DIR = "_update_pending"
BACKFILL_DIR = "_backfill"
STATUS_FILE = "_update_status.json"
COMMIT_FILE = "COMMIT"             # 三模型的新索引都已備妥、正在換上；中斷後先把這一步做完
LIBRARIES_FILE = "libraries.json"  # 聲淵管理模式的索引標記（與單庫索引路徑格式不同，不可互相同步）
DECODE_RULES_FILE = "decode_rules.txt"
DECODE_RULES = 3                   # 放寬「哪些音檔可分析」時加 1，下次更新會重試先前失敗的檔案一次
MODIFIED_CONFIRM_RATIO = 0.05
MODIFIED_CONFIRM_MIN = 100

MODEL_DIMS = {"clap2": 960, "glap": 1024, "dasheng": 768}


def _atomic_write_text(path: Path, text: str):
    tmp = path.with_name(path.name + ".tmp")
    tmp.write_text(text, encoding="utf-8")
    os.replace(tmp, path)


def _atomic_savez(path: Path, **arrays):
    tmp = path.with_name(path.name + ".tmp")
    with open(tmp, "wb") as f:
        np.savez(f, **arrays)
    os.replace(tmp, path)


def _write_status(out_root: Path, state: str, message: str, done: int = 0, total: int = 0, error: str = "", confirm: str = ""):
    data = {
        "state": state,
        "message": message,
        "done": done,
        "total": total,
        "error": error,
        "confirm": confirm,
        "updated_at": time.strftime("%Y-%m-%d %H:%M:%S"),
    }
    try:
        _atomic_write_text(out_root / STATUS_FILE, json.dumps(data, ensure_ascii=False))
    except Exception:
        pass


def scan_library_stats() -> tuple[dict[str, list[int]], list[str]]:
    """掃描所有音效庫。回傳（索引路徑 → [大小, 修改時間]，目前無法讀取的音效庫前綴）。"""
    if not LIBRARIES:
        raise SystemExit("[錯誤] 尚未加入音效庫")
    offline = [prefix for prefix, root in LIBRARIES if not os.path.isdir(root)]
    if len(offline) == len(LIBRARIES):
        raise SystemExit("[錯誤] 找不到音效庫路徑：" + "、".join(root for _, root in LIBRARIES))
    stats: dict[str, list[int]] = {}
    for prefix, root in LIBRARIES:
        if prefix not in offline:
            _scan_root(prefix, root, stats)
    return dict(sorted(stats.items())), offline


def _scan_root(prefix: str, root: str, stats: dict[str, list[int]]):
    root_len = len(root.rstrip("\\/")) + 1
    # 音效庫互相包含時，內層資料夾歸內層的庫，不重複收錄
    nested = {os.path.normcase(r) for _, r in LIBRARIES if os.path.normcase(r) != os.path.normcase(root)}
    stack = [root]
    while stack:
        cur = stack.pop()
        try:
            with os.scandir(cur) as it:
                for entry in it:
                    try:
                        if entry.is_dir(follow_symlinks=False):
                            if not entry.name.startswith(".") and os.path.normcase(entry.path) not in nested:
                                stack.append(entry.path)
                        elif entry.is_file(follow_symlinks=False):
                            if audio_ext(entry.name) in AUDIO_EXTS:
                                st = entry.stat(follow_symlinks=False)
                                rel = prefix + entry.path[root_len:]
                                stats[rel] = [int(st.st_size), int(st.st_mtime)]
                    except OSError:
                        pass
        except OSError:
            pass


def _is_modified(old_st: list[int], new_st: list[int]) -> bool:
    return old_st[0] != new_st[0] or abs(old_st[1] - new_st[1]) > 2


def match_renames(vanished_stats: dict[str, list[int]], added_stats: dict[str, list[int]]) -> dict[str, str]:
    """三層嚴格 1 對 1 唯一配對（僅處理 size > 0），避免同大檔案誤配。"""
    if not vanished_stats or not added_stats:
        return {}

    renames: dict[str, str] = {}
    used_old: set[str] = set()
    used_new: set[str] = set()

    def run_pass(key_fn):
        old_map: dict[tuple, str | None] = {}
        for p, st in vanished_stats.items():
            if p in used_old or st[0] <= 0:
                continue
            k = key_fn(p, st)
            old_map[k] = None if k in old_map else p

        new_map: dict[tuple, str | None] = {}
        for p, st in added_stats.items():
            if p in used_new or st[0] <= 0:
                continue
            k = key_fn(p, st)
            new_map[k] = None if k in new_map else p

        for k, op in old_map.items():
            if op is None:
                continue
            np_path = new_map.get(k)
            if np_path is None:
                continue
            used_old.add(op)
            used_new.add(np_path)
            renames[op] = np_path

    # ① 檔名 + 大小 + 修改時間（資料夾改名／整包搬移）
    run_pass(lambda p, st: (os.path.basename(p).lower(), int(st[0]), int(st[1])))
    # ② 同目錄 + 副檔名 + 大小 + 修改時間（同資料夾內音檔改名）
    run_pass(lambda p, st: (os.path.dirname(p).lower(), audio_ext(p), int(st[0]), int(st[1])))
    # ③ 副檔名 + 大小 + 修改時間（跨資料夾搬移兼改名）
    run_pass(lambda p, st: (audio_ext(p), int(st[0]), int(st[1])))
    return renames


def _remap_cid(cid: str, renames: dict[str, str]) -> str:
    if not renames:
        return cid
    if "#t=" in cid:
        base, suffix = cid.split("#t=", 1)
        new_base = renames.get(base)
        return f"{new_base}#t={suffix}" if new_base else cid
    return renames.get(cid, cid)


def _load_stats(out_root: Path) -> dict[str, list[int]] | None:
    p = out_root / STATS_FILE
    if not p.exists():
        return None
    try:
        return json.loads(p.read_text(encoding="utf-8"))
    except Exception:
        return None


def _save_stats(out_root: Path, stats: dict[str, list[int]]):
    _atomic_write_text(out_root / STATS_FILE, json.dumps(stats, ensure_ascii=False, separators=(",", ":")))


def _should_allow_bulk_change(prompt: str, force_delete: bool, interactive: bool = True) -> bool:
    """超過大量刪除／修改門檻時的安全確認：非互動模式絕不因 --yes 自動放行，必須顯式 --force-delete。"""
    if force_delete:
        return True
    # 不能只看 isatty：聲淵在背景啟動時，隱藏主控台與 NUL 都會被當成終端機，一詢問就卡住
    if not interactive or not sys.stdin or not sys.stdin.isatty():
        return False
    try:
        return input(prompt).strip().lower() in ("y", "yes")
    except EOFError:
        return False


def _decode_rules_outdated(out_root: Path) -> bool:
    """先前失敗的檔案是否為舊規則所判定（沒有紀錄即視為舊規則）。"""
    try:
        return int((out_root / DECODE_RULES_FILE).read_text(encoding="utf-8")) < DECODE_RULES
    except (OSError, ValueError):
        return True


def _select_retry_failed_files(
    failed_files: list[str],
    old_stats: dict[str, list[int]] | None,
    current_stats: dict[str, list[int]],
    retry_failed: bool,
) -> list[str]:
    """挑選應重試的先前失敗檔：顯式 --retry-failed 全重試，否則自動重試 size/mtime 已變動（疑似已修復）的檔案。"""
    if retry_failed:
        return list(failed_files)
    if old_stats is None:
        return []
    return [
        r for r in failed_files
        if r in old_stats and r in current_stats and _is_modified(old_stats[r], current_stats[r])
    ]


def _pick_device() -> str:
    return "cuda" if torch.cuda.is_available() else "cpu"


def _close_mmap(arr: np.ndarray | None) -> None:
    if arr is None:
        return
    mm = getattr(arr, "_mmap", None)
    if mm is not None:
        try:
            mm.close()
        except Exception:
            pass


def _chunked_speech_max(emb: np.ndarray, anchors: np.ndarray, chunk_rows: int = 16384) -> np.ndarray:
    """分塊計算 speech_sims（避免一次將整份 float16 矩陣轉成 float32 常駐記憶體）。"""
    n = emb.shape[0]
    if n == 0:
        return np.zeros(0, dtype=np.float32)
    at = anchors.T.astype(np.float32, copy=False)
    out = np.empty(n, dtype=np.float32)
    for s in range(0, n, chunk_rows):
        e = min(n, s + chunk_rows)
        chunk = np.asarray(emb[s:e], dtype=np.float32)
        norms = np.linalg.norm(chunk, axis=1, keepdims=True)
        chunk /= np.maximum(norms, 1e-12)
        out[s:e] = np.max(chunk @ at, axis=1)
    return out


def _stage_index(out_dir: Path, emb: np.ndarray, paths: list[str], speech_sims: np.ndarray | None = None):
    stage = out_dir / "_stage"
    if stage.exists():
        shutil.rmtree(stage)
    stage.mkdir(parents=True, exist_ok=True)
    with open(stage / "embeddings.npy", "wb") as f:
        np.save(f, emb if emb.dtype == np.float16 else emb.astype(np.float16))
    (stage / "paths.json").write_text(json.dumps(paths, ensure_ascii=False), encoding="utf-8")
    if speech_sims is not None:
        with open(stage / "speech_sims.npy", "wb") as f:
            np.save(f, speech_sims if speech_sims.dtype == np.float32 else speech_sims.astype(np.float32))
    return stage


def _commit_staged(out_dirs: list[Path]):
    for d in out_dirs:
        stage = d / "_stage"
        if not stage.exists():
            continue
        for fname in ("embeddings.npy", "paths.json", "speech_sims.npy"):
            src = stage / fname
            if src.exists():
                os.replace(src, d / fname)
        for stale in ("vo_mask.npy", "vo_mask.meta"):
            p = d / stale
            if p.exists():
                p.unlink()
        shutil.rmtree(stage, ignore_errors=True)


def _backfill_read(files: list[str], clips_of: dict, pool: ThreadPoolExecutor):
    def one(rel: str):
        full = to_full_path(rel)
        got: dict[str, np.ndarray | None] = {}
        for c in load_audio_clips_multi_sr(full, srs=(48000, 32000)):
            cid = f"{rel}#t={c['start']:.2f},{c['end']:.2f}" if c["is_subclip"] else rel
            got[cid] = c["wavs"][32000]
        out: dict[str, np.ndarray | None] = {}
        fallback = 0
        for cid in clips_of[rel]:
            if cid in got:
                out[cid] = got[cid]
                continue
            fallback += 1
            _, s, e = parse_clip_id(cid)
            reg = load_audio_region_multi_sr(full, s, e, srs=(32000,))
            out[cid] = reg[32000] if reg else None
        return out, fallback

    return list(pool.map(one, files))


def _run_backfill_clap2(out_root: Path):
    ref_file = out_root / "glap" / "paths.json"
    if not ref_file.exists():
        raise SystemExit("[錯誤] 找不到既有索引（glap/paths.json），無法執行補建。")
    out_dir = out_root / "clap2"
    work = out_dir / BACKFILL_DIR
    work.mkdir(parents=True, exist_ok=True)
    snap = work / "ref_paths.json"
    if not snap.exists():
        shutil.copyfile(ref_file, snap)
    ref_paths = json.loads(snap.read_text(encoding="utf-8"))

    clips_of: dict[str, list[str]] = {}
    for cid in ref_paths:
        clips_of.setdefault(cid.split("#t=")[0], []).append(cid)
    files = list(clips_of)
    n_shards = (len(files) + SHARD - 1) // SHARD
    done = {p.stem for p in work.glob("part_*.npz")}
    todo = [s for s in range(n_shards) if f"part_{s:05d}" not in done]

    print(
        f"[clap2] 補建索引：{len(ref_paths):,} 筆片段 / {len(files):,} 個音檔，共 {n_shards} 批"
        + (f"（已完成 {len(done)} 批，從中斷處繼續）" if done else ""),
        flush=True,
    )
    _write_status(out_root, "running", f"CLAP2-Large 補建中（{len(done)}/{n_shards} 批）", len(done), n_shards)

    limit_gpu_memory()
    model = None

    if todo:
        model = Clap2Model(device=_pick_device(), half_text=True)
        pool = ThreadPoolExecutor(max_workers=8)
        prefetch = ThreadPoolExecutor(max_workers=1)
        shard_files = lambda s: files[s * SHARD : (s + 1) * SHARD]
        fut = prefetch.submit(_backfill_read, shard_files(todo[0]), clips_of, pool)
        t0 = time.time()
        n_done_clips = 0
        n_missing = 0
        n_fallback = 0
        with open(out_root / "errors.log", "a", encoding="utf-8") as logf:
            for k, s in enumerate(todo):
                read = fut.result()
                if k + 1 < len(todo):
                    fut = prefetch.submit(_backfill_read, shard_files(todo[k + 1]), clips_of, pool)
                cids, wavs = [], []
                for (got, fb), rel in zip(read, shard_files(s)):
                    n_fallback += fb
                    for cid in clips_of[rel]:
                        cids.append(cid)
                        wavs.append(got.get(cid))
                emb = np.zeros((len(cids), MODEL_DIMS["clap2"]), np.float32)
                ok_idx = [i for i, w in enumerate(wavs) if w is not None]
                for i in range(len(cids)):
                    if wavs[i] is None:
                        logf.write(f"[clap2 補建] 讀不到片段，以零向量佔位: {cids[i]}\n")
                n_missing += len(cids) - len(ok_idx)
                for b in range(0, len(ok_idx), MINI_BATCH):
                    bi = ok_idx[b : b + MINI_BATCH]
                    try:
                        emb[bi] = model.embed_audio([wavs[i] for i in bi])
                    except Exception as e:
                        logf.write(f"[clap2 補建] 批次失敗 ({e}): {[cids[i] for i in bi[:3]]}\n")
                        n_missing += len(bi)
                logf.flush()
                _atomic_savez(work / f"part_{s:05d}.npz", emb=emb.astype(np.float16), paths=np.array(cids))
                n_done_clips += len(cids)
                el = time.time() - t0
                remain = el / (k + 1) * (len(todo) - k - 1)
                cur_batch = len(done) + k + 1
                _write_status(
                    out_root,
                    "running",
                    f"CLAP2-Large 補建 {cur_batch}/{n_shards} 批（預估剩 {remain/3600:.1f} 小時）",
                    cur_batch,
                    n_shards,
                )
                print(
                    f"  part_{s:05d} 完成 ({cur_batch}/{n_shards}) | 本次 {n_done_clips:,} 筆 | "
                    f"經過 {el/3600:.2f}h，預估剩餘 {remain/3600:.2f}h",
                    flush=True,
                )
        pool.shutdown()
        prefetch.shutdown()
        print(f"[clap2] 補建計算完成：缺失 {n_missing} 筆｜區間直讀 {n_fallback} 筆", flush=True)

    # 合併與對齊最新 glap/paths.json
    vec: dict[str, np.ndarray] = {}
    for p in sorted(work.glob("part_*.npz")):
        with np.load(p) as z:
            for cid, v in zip(z["paths"].tolist(), z["emb"]):
                vec[cid] = v

    cur_paths = json.loads(ref_file.read_text(encoding="utf-8"))
    extra = [c for c in cur_paths if c not in vec]
    if extra:
        print(f"[clap2] 補建期間索引有變動，另外補算 {len(extra)} 筆新片段…", flush=True)
        if model is None:
            model = Clap2Model(device=_pick_device(), half_text=True)
        extra_files: dict[str, list[str]] = {}
        for c in extra:
            extra_files.setdefault(c.split("#t=")[0], []).append(c)
        with ThreadPoolExecutor(max_workers=8) as pool:
            for got, _ in _backfill_read(list(extra_files), extra_files, pool):
                ok = [c for c, w in got.items() if w is not None]
                for c in got:
                    vec[c] = np.zeros(MODEL_DIMS["clap2"], np.float16)
                for b in range(0, len(ok), MINI_BATCH):
                    e = model.embed_audio([got[c] for c in ok[b : b + MINI_BATCH]])
                    for c, v in zip(ok[b : b + MINI_BATCH], e):
                        vec[c] = v.astype(np.float16)

    if model is None:
        model = Clap2Model(device=_pick_device(), half_text=True)
    anchors = model.get_speech_anchors()
    del model
    gc.collect()
    torch.cuda.empty_cache()

    dim = MODEL_DIMS["clap2"]
    final = np.empty((len(cur_paths), dim), dtype=np.float16)
    chunk_rows = 16384
    for s in range(0, len(cur_paths), chunk_rows):
        e = min(len(cur_paths), s + chunk_rows)
        blk = np.stack([vec[c] for c in cur_paths[s:e]]).astype(np.float32)
        final[s:e] = l2_normalize(blk).astype(np.float16)
    vec.clear()
    speech_sims = _chunked_speech_max(final, anchors)
    _stage_index(out_dir, final, cur_paths, speech_sims=speech_sims)
    _commit_staged([out_dir])
    shutil.rmtree(work, ignore_errors=True)
    _write_status(out_root, "done", f"CLAP2-Large 補建完成（{len(cur_paths):,} 筆）", n_shards, n_shards)
    print(f"✅ [clap2] 索引補建完成：{len(cur_paths):,} 筆（與 GLAP/Dasheng 100% 對齊）", flush=True)


def _read_files(rel_files: list[str], active_models: list[str], pool: ThreadPoolExecutor) -> list[tuple[str, list]]:
    """平行解碼一批音檔並做 48kHz 切點偵測（各模型共用切點，順序 100% 對齊）。"""
    srs = [48000]
    if "clap2" in active_models:
        srs.append(32000)
    if "glap" in active_models or "dasheng" in active_models:
        srs.append(16000)
    srs_t = tuple(sorted(set(srs), reverse=True))
    return list(pool.map(lambda rel: (rel, load_audio_clips_multi_sr(to_full_path(rel), srs=srs_t)), rel_files))


def _embed_files_multi_model(
    read: list[tuple[str, list]],
    active_models: list[str],
    models_obj: dict[str, object],
    logf,
) -> tuple[list[str], dict[str, list[np.ndarray]]]:
    """對一批已解碼的音檔抽出目標模型向量。"""
    cids: list[str] = []
    wavs_by_sr: dict[int, list[np.ndarray]] = {32000: [], 16000: []}
    for rel, clips in read:
        if not clips:
            logf.write(f"[update] {explain_no_clips(to_full_path(rel))}：{rel}\n")
            continue
        for c in clips:
            cid = f"{rel}#t={c['start']:.2f},{c['end']:.2f}" if c["is_subclip"] else rel
            cids.append(cid)
            for sr in wavs_by_sr:
                if sr in c["wavs"]:
                    wavs_by_sr[sr].append(c["wavs"][sr])

    if not cids:
        return [], {m: [] for m in active_models}

    embs: dict[str, list[np.ndarray]] = {m: [] for m in active_models}
    for b in range(0, len(cids), MINI_BATCH):
        if "clap2" in active_models:
            c2_w = wavs_by_sr[32000][b : b + MINI_BATCH]
            c2_e = models_obj["clap2"].embed_audio(c2_w)  # type: ignore[attr-defined]
            embs["clap2"].extend(list(c2_e))

    # GLAP / Dasheng 一次只算一個片段：同批計算時，短片段會被補長到同批最長，音量基準也取自整批，
    # 向量會隨同批的其他音檔改變（實測相似度平均掉到 0.86~0.93）。逐一計算速度相同，且與查詢時算法一致。
    for w in wavs_by_sr[16000]:
        if "glap" in active_models and "dasheng" in active_models:
            g_e, d_e = models_obj["glap"].embed_audio_both([w])  # type: ignore[attr-defined]
            embs["glap"].append(g_e[0])
            embs["dasheng"].append(d_e[0])
        elif "glap" in active_models:
            embs["glap"].append(models_obj["glap"].embed_audio([w])[0])  # type: ignore[attr-defined]
        elif "dasheng" in active_models:
            embs["dasheng"].append(models_obj["dasheng"].embed_audio([w])[0])  # type: ignore[attr-defined]
    return cids, embs


def _eta_text(seconds: float) -> str:
    minutes = max(1, round(seconds / 60))
    return f"約剩 {minutes // 60} 小時 {minutes % 60} 分" if minutes >= 60 else f"約剩 {minutes} 分"


def _require_online(rel_files: list[str]):
    """這批音檔所在的音效庫若離線就中止，免得整批被當成「無法解碼」而永久略過。"""
    needed = {prefix_of(r) for r in rel_files}
    for prefix, root in LIBRARIES:
        if prefix in needed and not os.path.isdir(root):
            raise RuntimeError(f"音效庫未連接：{root}。接上後再按一次即可從中斷處繼續")
    if None in needed:
        raise RuntimeError("音效庫清單已變更，無法接續上次的進度")


def _save_libraries(out_root: Path, purge: bool):
    """記下索引收錄過哪些音效庫；使用者選擇保留的已移除庫也要留著，之後才能再問要不要清除。"""
    if not APP_MODE:
        return
    path = out_root / LIBRARIES_FILE
    known: dict[str, str] = {}
    if path.exists() and not purge:
        try:
            known = json.loads(path.read_text(encoding="utf-8"))
        except Exception:
            known = {}
    known.update(LIBRARIES)
    _atomic_write_text(path, json.dumps(known, ensure_ascii=False))


def _finish_update(out_root: Path, pending: Path, plan: dict):
    """換上新索引並收尾。每一步都可重複執行，中斷後再跑一次結果相同。"""
    active_models: list[str] = plan["models"]
    _commit_staged([out_root / m for m in active_models])
    shutil.copyfile(pending / STATS_FILE, out_root / STATS_FILE)

    # 更新 targets.txt
    stats_all = json.loads((out_root / STATS_FILE).read_text(encoding="utf-8"))
    _atomic_write_text(out_root / "targets.txt", "\n".join(sorted(stats_all.keys())) + "\n")
    _save_libraries(out_root, purge=bool(plan.get("purge")))
    if plan.get("decode_rules"):
        _atomic_write_text(out_root / DECODE_RULES_FILE, str(plan["decode_rules"]))

    ref_len = len(json.loads((out_root / active_models[0] / "paths.json").read_text(encoding="utf-8")))
    summary = plan.get("summary", {})
    detail_parts = []
    for key, label in (("added", "新增"), ("renamed", "改名"), ("modified", "變更"), ("removed", "移除")):
        if summary.get(key):
            detail_parts.append(f"{label} {summary[key]}")
    detail_txt = ("｜" + " · ".join(detail_parts)) if detail_parts else ""
    title = "AI 索引建立完成" if plan.get("fresh") else "增量更新完成"
    shutil.rmtree(pending, ignore_errors=True)
    _write_status(out_root, "done", f"{title}（總計 {ref_len:,} 筆{detail_txt}）", 1, 1)
    print(f"✅ {title}：總計 {ref_len:,} 筆片段{detail_txt}（模型：{', '.join(active_models)}）", flush=True)


def _execute_update_plan(out_root: Path):
    pending = out_root / PENDING_DIR
    plan = json.loads((pending / "plan.json").read_text(encoding="utf-8"))
    active_models: list[str] = plan["models"]
    files_to_embed: list[str] = plan["embed"]
    # 要計算的檔案一併從舊索引排除：正常情況舊索引沒有它們，中斷重做時才不會重複收錄
    files_to_drop: set[str] = set(plan["drop"]) | set(files_to_embed)
    fresh = bool(plan.get("fresh"))

    if (pending / COMMIT_FILE).exists():
        _finish_update(out_root, pending, plan)
        return
    renames: dict[str, str] = plan.get("renames", {})

    models_obj: dict[str, object] = {}
    if files_to_embed:
        limit_gpu_memory()
        if "clap2" in active_models:
            models_obj["clap2"] = Clap2Model(device=_pick_device(), half_text=True)
        if "glap" in active_models:
            models_obj["glap"] = GlapModel(device=_pick_device(), half_text=True)
        if "dasheng" in active_models:
            if "glap" in models_obj:
                models_obj["dasheng"] = DashengModel(device=_pick_device(), shared_glap=models_obj["glap"])  # type: ignore[arg-type]
            else:
                models_obj["dasheng"] = DashengModel(device=_pick_device())

    # 舊版留下的計畫沒有 shard 欄位，沿用原本的 2000 才能接續
    shard = int(plan.get("shard", SHARD))
    n_files = len(files_to_embed)
    n_shards = (n_files + shard - 1) // shard
    todo = [s for s in range(n_shards) if not (pending / f"up_{s:05d}.npz").exists()]
    shard_files = lambda s: files_to_embed[s * shard : (s + 1) * shard]
    verb = "建立索引" if fresh else "增量更新"
    with open(out_root / "errors.log", "a", encoding="utf-8") as logf:
        with ThreadPoolExecutor(max_workers=8) as pool, ThreadPoolExecutor(max_workers=1) as prefetch:
            if todo:
                _require_online(shard_files(todo[0]))
                nxt = prefetch.submit(_read_files, shard_files(todo[0]), active_models, pool)
                t0 = time.time()
            for k, s in enumerate(todo):
                files_done = min(n_files, s * shard)
                eta = f"，{_eta_text((time.time() - t0) / k * (len(todo) - k))}" if k else ""
                _write_status(out_root, "running", f"{verb} {files_done:,}/{n_files:,} 個音檔{eta}", files_done, n_files)

                read = nxt.result()
                _require_online(shard_files(s))
                if k + 1 < len(todo):
                    nxt = prefetch.submit(_read_files, shard_files(todo[k + 1]), active_models, pool)
                cids, embs = _embed_files_multi_model(read, active_models, models_obj, logf)
                logf.flush()
                save_kw: dict[str, object] = {"paths": np.array(cids, dtype=str)}
                for m in active_models:
                    arr = np.stack(embs[m]).astype(np.float16) if embs[m] else np.zeros((0, MODEL_DIMS[m]), np.float16)
                    save_kw[f"emb_{m}"] = arr
                _atomic_savez(pending / f"up_{s:05d}.npz", **save_kw)
                print(f"  批次 {s+1}/{n_shards} 完成（新增片段 {len(cids)} 筆）", flush=True)

    # 合併新片段 + 移除舊片段 + 改名原地遷移
    parts = [pending / f"up_{s:05d}.npz" for s in range(n_shards)]
    new_cids: list[str] = []
    for part in parts:
        with np.load(part) as z:
            new_cids.extend(z["paths"].tolist())
    if fresh and not new_cids:
        raise RuntimeError("音效庫裡沒有可以分析的音檔")

    _write_status(out_root, "running", "正在整理索引路徑與合併向量…", n_files, max(1, n_files))

    # 僅在有新片段或缺少合法 speech_sims.npy 時才載入 GPU anchors，純改名／純刪除零顯卡負載
    speech_anchors: dict[str, np.ndarray] = {}
    for m in active_models:
        d = out_root / m
        dim = MODEL_DIMS[m]
        has_old = (d / "paths.json").exists()
        old_paths = json.loads((d / "paths.json").read_text(encoding="utf-8")) if has_old else []
        keep_mask = np.array([parse_clip_id(p)[0] not in files_to_drop for p in old_paths], dtype=bool)
        kept_paths = [_remap_cid(p, renames) for p, k in zip(old_paths, keep_mask) if k]
        merged_paths = kept_paths + new_cids

        # 直接分塊寫進暫存索引檔：首次建立大型音效庫時，不必把所有向量放進記憶體
        stage = d / "_stage"
        if stage.exists():
            shutil.rmtree(stage)
        stage.mkdir(parents=True)
        if merged_paths:
            merged_emb = np.lib.format.open_memmap(
                stage / "embeddings.npy", mode="w+", dtype=np.float16, shape=(len(merged_paths), dim)
            )
        else:
            merged_emb = np.zeros((0, dim), np.float16)
            np.save(stage / "embeddings.npy", merged_emb)

        pos = 0
        if has_old:
            old_emb_mm = np.load(d / "embeddings.npy", mmap_mode="r")
            try:
                keep_idx = np.flatnonzero(keep_mask)
                for b in range(0, len(keep_idx), 16384):
                    rows = keep_idx[b : b + 16384]
                    merged_emb[pos : pos + len(rows)] = old_emb_mm[rows]
                    pos += len(rows)
            finally:
                _close_mmap(old_emb_mm)
                del old_emb_mm
        add_from = pos
        for part in parts:
            with np.load(part) as z:
                add = z[f"emb_{m}"]
            if len(add):
                merged_emb[pos : pos + len(add)] = l2_normalize(add.astype(np.float32)).astype(np.float16)
                pos += len(add)

        merged_sp = None
        if m in ("clap2", "glap"):
            sp_file = d / "speech_sims.npy"
            sp_loaded = None
            if sp_file.exists():
                try:
                    sp_arr = np.load(sp_file)
                    if sp_arr.shape == (len(old_paths),):
                        sp_loaded = sp_arr.astype(np.float32, copy=False)
                except Exception:
                    sp_loaded = None

            if sp_loaded is not None and not new_cids:
                merged_sp = sp_loaded[keep_mask]
            else:
                if m not in speech_anchors:
                    if m not in models_obj:
                        limit_gpu_memory()
                        models_obj[m] = Clap2Model(device=_pick_device(), half_text=True) if m == "clap2" else GlapModel(device=_pick_device(), half_text=True)
                    speech_anchors[m] = models_obj[m].get_speech_anchors()  # type: ignore[attr-defined]
                if sp_loaded is not None:
                    add_sp = _chunked_speech_max(merged_emb[add_from:], speech_anchors[m])
                    merged_sp = np.concatenate([sp_loaded[keep_mask], add_sp], axis=0)
                else:
                    merged_sp = _chunked_speech_max(merged_emb, speech_anchors[m])

        if isinstance(merged_emb, np.memmap):
            merged_emb.flush()
            _close_mmap(merged_emb)
        del merged_emb
        (stage / "paths.json").write_text(json.dumps(merged_paths, ensure_ascii=False), encoding="utf-8")
        if merged_sp is not None:
            np.save(stage / "speech_sims.npy", merged_sp.astype(np.float32, copy=False))

    models_obj.clear()
    gc.collect()
    if torch.cuda.is_available():
        torch.cuda.empty_cache()

    # 全部備妥才開始換檔；從這裡起中斷，下次會先把換檔做完
    (pending / COMMIT_FILE).write_text("", encoding="utf-8")
    _finish_update(out_root, pending, plan)


def _run_update(out_root: Path, auto_yes: bool = False, retry_failed: bool = False, force_delete: bool = False, purge_removed: bool = False):
    active_models = [m for m in ALL_MODELS if (out_root / m / "paths.json").exists()]
    fresh = not active_models
    if fresh and APP_MODE:
        active_models = list(ALL_MODELS)
        out_root.mkdir(parents=True, exist_ok=True)
    elif fresh:
        raise SystemExit(f"[錯誤] 在 {out_root} 找不到任何既有索引（glap/dasheng/clap2）。")

    if "clap2" not in active_models:
        print("ℹ️ 偵測到 clap2 索引尚未補建，本次將同步更新既有模型：" + ", ".join(active_models), flush=True)

    if (out_root / PENDING_DIR / "plan.json").exists():
        plan = json.loads((out_root / PENDING_DIR / "plan.json").read_text(encoding="utf-8"))
        if any(prefix_of(r) is None for r in plan["embed"]):
            # 其間有音效庫被移出聲淵：原計畫已不適用，重新比對（已算好的批次無法對應，只能重算）
            print("音效庫清單已變更，重新比對…", flush=True)
            shutil.rmtree(out_root / PENDING_DIR)
        else:
            print("偵測到上次未完成的更新，先從中斷處繼續…", flush=True)
            _execute_update_plan(out_root)
            fresh = False

    _write_status(out_root, "scanning", "正在掃描音效庫…")
    current_stats, offline = scan_library_stats()

    ref_file = out_root / active_models[0] / "paths.json"
    ref_paths = json.loads(ref_file.read_text(encoding="utf-8")) if ref_file.exists() else []
    indexed_files = {parse_clip_id(p)[0] for p in ref_paths}

    # 硬防護：掃描到 0 個音檔但既有索引非空（例如硬碟未掛載），即使非互動模式也不允許誤清空
    if len(current_stats) == 0 and len(indexed_files) > 0:
        msg = f"掃描到 0 個音檔但既有索引有 {len(indexed_files):,} 筆，疑似音效庫磁碟未掛載，已中止更新"
        _write_status(out_root, "error", msg, error=msg)
        print(f"⚠️ {msg}", flush=True)
        return

    old_stats = _load_stats(out_root)
    offline_note = ""
    if APP_MODE:
        # 資料夾還在卻一個音檔都沒有、索引裡卻有：多半是磁碟掛載異常，同樣當成離線
        present = {prefix_of(r) for r in current_stats}
        had = {prefix_of(r) for r in indexed_files}
        offline += [p for p, _ in LIBRARIES if p not in offline and p in had and p not in present]
        if offline:
            offline_note = f"｜未連接、保留原索引：{'、'.join(p.strip('@').rstrip(chr(92)) for p in offline)}"

        # 離線的庫沿用上次的紀錄；已移出聲淵的庫，使用者同意清除前也先保留
        def _keep_as_is(rel: str) -> bool:
            prefix = prefix_of(rel)
            return prefix in offline or (prefix is None and not purge_removed)

        for rel, st in (old_stats or {}).items():
            if _keep_as_is(rel):
                current_stats[rel] = st
        current_set = set(current_stats) | {r for r in indexed_files if _keep_as_is(r)}
    else:
        current_set = set(current_stats)

    targets_file = out_root / "targets.txt"
    known_scanned = set(targets_file.read_text(encoding="utf-8").splitlines()) if targets_file.exists() else set()

    new_files_set = current_set - indexed_files - known_scanned
    removed_files_set = indexed_files - current_set

    renames: dict[str, str] = {}
    if old_stats is not None and new_files_set and removed_files_set:
        vanished_stats = {r: old_stats[r] for r in removed_files_set if r in old_stats}
        added_stats = {r: current_stats[r] for r in new_files_set if r in current_stats}
        renames = match_renames(vanished_stats, added_stats)
        if renames:
            new_files_set -= set(renames.values())
            removed_files_set -= set(renames.keys())

    new_files = sorted(new_files_set)
    removed_files = sorted(removed_files_set)

    # 先扣掉已識別的改名，再檢查異常大量刪除門檻（不受 --yes 繞過，僅允許互動確認或 --force-delete）
    purged = {r for r in removed_files if prefix_of(r) is None}      # 使用者已同意清除的庫，不算異常
    vanished = len(removed_files) - len(purged)
    remove_thresh = max(len(indexed_files) * MODIFIED_CONFIRM_RATIO, MODIFIED_CONFIRM_MIN)
    if vanished > remove_thresh:
        msg = f"偵測到 {vanished} 個已索引音檔消失，超過 {MODIFIED_CONFIRM_RATIO:.0%}，為防止誤刪已停止"
        msg += "" if APP_MODE else "（請手動執行 .bat 確認或加上 --force-delete）"
        if not _should_allow_bulk_change(f"⚠️ {msg}\n確定移除嗎？(y/N) ", force_delete=force_delete, interactive=not auto_yes):
            _write_status(out_root, "error", msg, total=vanished, error=msg, confirm="removed" if APP_MODE else "")
            print(msg, flush=True)
            return

    failed_files = sorted((current_set & known_scanned) - indexed_files)
    retry_files = _select_retry_failed_files(failed_files, old_stats, current_stats, retry_failed)
    decode_rules = 0
    if _decode_rules_outdated(out_root):
        # 分析規則已放寬：先前失敗的檔案重試一次。未連接的庫這次讀不到，留待接上後再試，先不記為已完成
        reachable = [r for r in failed_files if prefix_of(r) not in offline and to_full_path(r)]
        retry_files = sorted(set(retry_files) | set(reachable))
        if len(reachable) == len(failed_files):
            decode_rules = DECODE_RULES

    modified_files: list[str] = []
    skipped_modified: set[str] = set()
    if old_stats is not None:
        modified_files = sorted(
            r for r in (current_set & indexed_files) if r in old_stats and _is_modified(old_stats[r], current_stats[r])
        )
        mod_thresh = max(len(indexed_files) * MODIFIED_CONFIRM_RATIO, MODIFIED_CONFIRM_MIN)
        if len(modified_files) > mod_thresh:
            msg = f"偵測到 {len(modified_files)} 個檔案修改時間變動超過 {MODIFIED_CONFIRM_RATIO:.0%}，已略過"
            # --force-delete 只代表同意移除，不連帶同意重算
            if not _should_allow_bulk_change(f"⚠️ {msg}\n是否全部重算？(y/N) ", force_delete=False, interactive=not auto_yes):
                skipped_modified = set(modified_files)
                modified_files = []

    print(
        f"增量比對：新增 {len(new_files)} ｜ 改名 {len(renames)} ｜ 修改 {len(modified_files)} ｜ 移除 {len(removed_files)} ｜ 先前失敗 {len(failed_files)}",
        flush=True,
    )

    new_stats = {r: (old_stats[r] if (old_stats and r in skipped_modified) else st) for r, st in current_stats.items()}
    files_to_embed = sorted(set(new_files) | set(modified_files) | set(retry_files))
    files_to_drop = sorted(set(removed_files) | set(modified_files))

    if not files_to_embed and not files_to_drop and not renames:
        if old_stats != new_stats:
            _save_stats(out_root, new_stats)
        _save_libraries(out_root, purge=purge_removed)
        if decode_rules:
            _atomic_write_text(out_root / DECODE_RULES_FILE, str(decode_rules))
        if fresh:
            raise RuntimeError("音效庫裡沒有找到音檔")
        _write_status(out_root, "done", "索引已是最新狀態" + offline_note, 1, 1)
        print("✅ 索引已是最新狀態，無需更新！", flush=True)
        return

    if APP_MODE and files_to_embed:
        # 平均每檔約 1.6 個片段、每片段三模型共約 5.5 KB；暫存批次與正式索引各一份
        need = int(len(files_to_embed) * 1.6 * sum(MODEL_DIMS.values()) * 2 * 2) + 200 * 1024 * 1024
        free = shutil.disk_usage(out_root).free
        if free < need:
            raise RuntimeError(f"磁碟空間不足：建立索引約需 {need / 1e9:.1f} GB，目前可用 {free / 1e9:.1f} GB")

    pending = out_root / PENDING_DIR
    if pending.exists():
        shutil.rmtree(pending)
    pending.mkdir(parents=True)
    _atomic_write_text(pending / STATS_FILE, json.dumps(new_stats, ensure_ascii=False, separators=(",", ":")))
    _atomic_write_text(
        pending / "plan.json",
        json.dumps(
            {
                "models": active_models,
                "fresh": fresh,
                "shard": UPDATE_SHARD,
                "purge": purge_removed,
                "decode_rules": decode_rules,
                "embed": files_to_embed,
                "drop": files_to_drop,
                "renames": renames,
                "summary": {
                    "added": len(new_files),
                    "renamed": len(renames),
                    "modified": len(modified_files),
                    "removed": len(removed_files),
                },
            },
            ensure_ascii=False,
        ),
    )
    _execute_update_plan(out_root)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default="index_full")
    ap.add_argument("--backfill", choices=["clap2"], help="依既有 glap/paths.json 補建指定模型索引")
    ap.add_argument("--update", action="store_true", help="增量更新索引")
    ap.add_argument("--retry-failed", action="store_true")
    ap.add_argument("--yes", action="store_true", help="非互動模式，不詢問（大量移除與重算預設不執行）")
    ap.add_argument("--force-delete", action="store_true", help="非互動模式下強制允許超過閾值的大量移除")
    ap.add_argument("--purge-removed", action="store_true", help="清除已從聲淵移除的音效庫索引")
    args = ap.parse_args()

    out_root = HERE / args.out
    if args.backfill == "clap2":
        _run_backfill_clap2(out_root)
    elif args.update:
        try:
            _run_update(
                out_root,
                auto_yes=args.yes,
                retry_failed=args.retry_failed,
                force_delete=args.force_delete,
                purge_removed=args.purge_removed,
            )
        except (Exception, SystemExit) as ex:
            if APP_MODE:
                msg = str(ex).removeprefix("[錯誤] ")
                _write_status(out_root, "error", msg, error=msg)
            raise
    else:
        ap.error("請指定 --backfill clap2 或 --update")


if __name__ == "__main__":
    main()
