"""音匣 AI 索引建置與維護器（CLAP2-Large + GLAP + Dasheng 三模型對齊）：
  1. --backfill clap2 --out index_full   依既有 glap/paths.json 補建 CLAP2-Large 向量（支援斷點續跑）
  2. --update --out index_full           增量掃描主音效庫新增 / 修改 / 移除，三模型同步更新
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
    AUDIO_EXTS,
    HERE,
    LIB_ROOT,
    Clap2Model,
    DashengModel,
    GlapModel,
    l2_normalize,
    limit_gpu_memory,
    load_audio_clips_multi_sr,
    load_audio_region_multi_sr,
    parse_clip_id,
)

SHARD = 2000
MINI_BATCH = 64
STATS_FILE = "file_stats.json"
PENDING_DIR = "_update_pending"
BACKFILL_DIR = "_backfill"
STATUS_FILE = "_update_status.json"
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


def _write_status(out_root: Path, state: str, message: str, done: int = 0, total: int = 0, error: str = ""):
    data = {
        "state": state,
        "message": message,
        "done": done,
        "total": total,
        "error": error,
        "updated_at": time.strftime("%Y-%m-%d %H:%M:%S"),
    }
    try:
        _atomic_write_text(out_root / STATUS_FILE, json.dumps(data, ensure_ascii=False))
    except Exception:
        pass


def scan_library_stats() -> dict[str, list[int]]:
    if not LIB_ROOT or not os.path.isdir(LIB_ROOT):
        raise SystemExit(f"[錯誤] 找不到音效庫路徑：{LIB_ROOT}")
    root_len = len(LIB_ROOT.rstrip("\\/")) + 1
    stats: dict[str, list[int]] = {}
    stack = [LIB_ROOT]
    while stack:
        cur = stack.pop()
        try:
            with os.scandir(cur) as it:
                for entry in it:
                    try:
                        if entry.is_dir(follow_symlinks=False):
                            if not entry.name.startswith("."):
                                stack.append(entry.path)
                        elif entry.is_file(follow_symlinks=False):
                            if os.path.splitext(entry.name)[1].lower() in AUDIO_EXTS:
                                st = entry.stat(follow_symlinks=False)
                                rel = entry.path[root_len:]
                                stats[rel] = [int(st.st_size), int(st.st_mtime)]
                    except OSError:
                        pass
        except OSError:
            pass
    return dict(sorted(stats.items()))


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
    run_pass(lambda p, st: (os.path.dirname(p).lower(), os.path.splitext(p)[1].lower(), int(st[0]), int(st[1])))
    # ③ 副檔名 + 大小 + 修改時間（跨資料夾搬移兼改名）
    run_pass(lambda p, st: (os.path.splitext(p)[1].lower(), int(st[0]), int(st[1])))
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


def _should_allow_bulk_change(prompt: str, force_delete: bool) -> bool:
    """超過大量刪除／修改門檻時的安全確認：非互動模式絕不因 --yes 自動放行，必須顯式 --force-delete。"""
    if force_delete:
        return True
    if not sys.stdin or not sys.stdin.isatty():
        return False
    try:
        return input(prompt).strip().lower() in ("y", "yes")
    except EOFError:
        return False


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
        full = os.path.join(LIB_ROOT, rel)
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


def _embed_files_multi_model(
    rel_files: list[str],
    active_models: list[str],
    models_obj: dict[str, object],
    logf,
) -> tuple[list[str], dict[str, list[np.ndarray]]]:
    """對一批相對路徑執行 48kHz 切點偵測並同步抽出目標模型向量（保證切點與順序 100% 對齊）。"""
    srs = [48000]
    if "clap2" in active_models:
        srs.append(32000)
    if "glap" in active_models or "dasheng" in active_models:
        srs.append(16000)
    srs_t = tuple(sorted(set(srs), reverse=True))

    def read_one(rel: str):
        full = os.path.join(LIB_ROOT, rel)
        return rel, load_audio_clips_multi_sr(full, srs=srs_t)

    cids: list[str] = []
    wavs_by_sr: dict[int, list[np.ndarray]] = {sr: [] for sr in srs_t if sr != 48000}
    with ThreadPoolExecutor(max_workers=8) as pool:
        for rel, clips in pool.map(read_one, rel_files):
            if not clips:
                logf.write(f"[update] 無法解碼或無聲：{rel}\n")
                continue
            for c in clips:
                cid = f"{rel}#t={c['start']:.2f},{c['end']:.2f}" if c["is_subclip"] else rel
                cids.append(cid)
                for sr in wavs_by_sr:
                    wavs_by_sr[sr].append(c["wavs"][sr])

    if not cids:
        return [], {m: [] for m in active_models}

    embs: dict[str, list[np.ndarray]] = {m: [] for m in active_models}
    for b in range(0, len(cids), MINI_BATCH):
        if "clap2" in active_models:
            c2_w = wavs_by_sr[32000][b : b + MINI_BATCH]
            c2_e = models_obj["clap2"].embed_audio(c2_w)  # type: ignore[attr-defined]
            embs["clap2"].extend(list(c2_e))
        if "glap" in active_models and "dasheng" in active_models:
            g_w = wavs_by_sr[16000][b : b + MINI_BATCH]
            g_e, d_e = models_obj["glap"].embed_audio_both(g_w)  # type: ignore[attr-defined]
            embs["glap"].extend(list(g_e))
            embs["dasheng"].extend(list(d_e))
        elif "glap" in active_models:
            g_w = wavs_by_sr[16000][b : b + MINI_BATCH]
            embs["glap"].extend(list(models_obj["glap"].embed_audio(g_w)))  # type: ignore[attr-defined]
        elif "dasheng" in active_models:
            d_w = wavs_by_sr[16000][b : b + MINI_BATCH]
            embs["dasheng"].extend(list(models_obj["dasheng"].embed_audio(d_w)))  # type: ignore[attr-defined]
    return cids, embs


def _execute_update_plan(out_root: Path):
    pending = out_root / PENDING_DIR
    plan = json.loads((pending / "plan.json").read_text(encoding="utf-8"))
    active_models: list[str] = plan["models"]
    files_to_embed: list[str] = plan["embed"]
    files_to_drop: set[str] = set(plan["drop"])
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

    n_shards = (len(files_to_embed) + SHARD - 1) // SHARD if files_to_embed else 0
    with open(out_root / "errors.log", "a", encoding="utf-8") as logf:
        for s in range(n_shards):
            part_file = pending / f"up_{s:05d}.npz"
            if part_file.exists():
                continue
            chunk = files_to_embed[s * SHARD : (s + 1) * SHARD]
            _write_status(out_root, "running", f"增量更新計算中 ({s+1}/{n_shards} 批)", s, n_shards)
            cids, embs = _embed_files_multi_model(chunk, active_models, models_obj, logf)
            save_kw: dict[str, object] = {"paths": np.array(cids)}
            for m in active_models:
                arr = np.stack(embs[m]).astype(np.float16) if embs[m] else np.zeros((0, MODEL_DIMS[m]), np.float16)
                save_kw[f"emb_{m}"] = arr
            _atomic_savez(part_file, **save_kw)
            print(f"  增量批次 {s+1}/{n_shards} 完成（新增片段 {len(cids)} 筆）", flush=True)

    # 合併新片段 + 移除舊片段 + 改名原地遷移
    new_cids: list[str] = []
    new_embs: dict[str, list[np.ndarray]] = {m: [] for m in active_models}
    for s in range(n_shards):
        with np.load(pending / f"up_{s:05d}.npz") as z:
            p_list = z["paths"].tolist()
            if not p_list:
                continue
            new_cids.extend(p_list)
            for m in active_models:
                new_embs[m].append(z[f"emb_{m}"].astype(np.float32))

    if renames or files_to_drop or not new_cids:
        _write_status(out_root, "running", "正在整理索引路徑與合併向量…", n_shards, max(1, n_shards))

    # 僅在有新片段或缺少合法 speech_sims.npy 時才載入 GPU anchors，純改名／純刪除零顯卡負載
    speech_anchors: dict[str, np.ndarray] = {}
    out_dirs = [out_root / m for m in active_models]
    for m in active_models:
        d = out_root / m
        old_paths = json.loads((d / "paths.json").read_text(encoding="utf-8"))
        old_emb_mm = np.load(d / "embeddings.npy", mmap_mode="r")
        try:
            keep_mask = np.array([parse_clip_id(p)[0] not in files_to_drop for p in old_paths], dtype=bool)
            kept_paths = [_remap_cid(p, renames) for p, k in zip(old_paths, keep_mask) if k]
            kept_emb = np.asarray(old_emb_mm[keep_mask], dtype=np.float16)
        finally:
            _close_mmap(old_emb_mm)
            del old_emb_mm

        if new_cids:
            add_emb_f32 = l2_normalize(np.concatenate(new_embs[m], axis=0))
            add_emb_f16 = add_emb_f32.astype(np.float16)
            merged_paths = kept_paths + new_cids
            merged_emb = np.concatenate([kept_emb, add_emb_f16], axis=0)
            del kept_emb, add_emb_f16
        else:
            add_emb_f32 = None
            merged_paths = kept_paths
            merged_emb = kept_emb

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
                if sp_loaded is not None and add_emb_f32 is not None:
                    kept_sp = sp_loaded[keep_mask]
                    add_sp = np.max(add_emb_f32 @ speech_anchors[m].T, axis=1).astype(np.float32)
                    merged_sp = np.concatenate([kept_sp, add_sp], axis=0)
                else:
                    merged_sp = _chunked_speech_max(merged_emb, speech_anchors[m])
            del add_emb_f32

        _stage_index(d, merged_emb, merged_paths, speech_sims=merged_sp)
        del merged_emb

    _commit_staged(out_dirs)
    shutil.copyfile(pending / STATS_FILE, out_root / STATS_FILE)

    # 更新 targets.txt
    stats_all = json.loads((out_root / STATS_FILE).read_text(encoding="utf-8"))
    _atomic_write_text(out_root / "targets.txt", "\n".join(sorted(stats_all.keys())) + "\n")
    shutil.rmtree(pending, ignore_errors=True)

    models_obj.clear()
    gc.collect()
    if torch.cuda.is_available():
        torch.cuda.empty_cache()

    ref_len = len(json.loads((out_dirs[0] / "paths.json").read_text(encoding="utf-8")))
    summary = plan.get("summary", {})
    detail_parts = []
    if summary.get("added"):
        detail_parts.append(f"新增 {summary['added']}")
    if summary.get("renamed"):
        detail_parts.append(f"改名 {summary['renamed']}")
    if summary.get("modified"):
        detail_parts.append(f"變更 {summary['modified']}")
    if summary.get("removed"):
        detail_parts.append(f"移除 {summary['removed']}")
    detail_txt = ("｜" + " · ".join(detail_parts)) if detail_parts else ""
    _write_status(out_root, "done", f"增量更新完成（總計 {ref_len:,} 筆{detail_txt}）", 1, 1)
    print(f"✅ 增量更新完成：總計 {ref_len:,} 筆片段{detail_txt}（模型：{', '.join(active_models)}）", flush=True)


def _run_update(out_root: Path, auto_yes: bool = False, retry_failed: bool = False, force_delete: bool = False):
    active_models = [m for m in ALL_MODELS if (out_root / m / "paths.json").exists()]
    if not active_models:
        raise SystemExit(f"[錯誤] 在 {out_root} 找不到任何既有索引（glap/dasheng/clap2）。")

    if "clap2" not in active_models:
        print("ℹ️ 偵測到 clap2 索引尚未補建，本次將同步更新既有模型：" + ", ".join(active_models), flush=True)

    if (out_root / PENDING_DIR / "plan.json").exists():
        print("偵測到上次未完成的增量更新，先從中斷處繼續…", flush=True)
        _execute_update_plan(out_root)

    _write_status(out_root, "scanning", "正在掃描主音效庫異動…")
    current_stats = scan_library_stats()
    current_set = set(current_stats)

    ref_paths = json.loads((out_root / active_models[0] / "paths.json").read_text(encoding="utf-8"))
    indexed_files = {parse_clip_id(p)[0] for p in ref_paths}

    # 硬防護：掃描到 0 個音檔但既有索引非空（例如硬碟未掛載），即使非互動模式也不允許誤清空
    if len(current_stats) == 0 and len(indexed_files) > 0:
        msg = f"掃描到 0 個音檔但既有索引有 {len(indexed_files):,} 筆，疑似音效庫磁碟未掛載，已中止更新"
        _write_status(out_root, "error", msg, error=msg)
        print(f"⚠️ {msg}", flush=True)
        return

    targets_file = out_root / "targets.txt"
    known_scanned = set(targets_file.read_text(encoding="utf-8").splitlines()) if targets_file.exists() else set()

    new_files_set = current_set - indexed_files - known_scanned
    removed_files_set = indexed_files - current_set

    old_stats = _load_stats(out_root)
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
    remove_thresh = max(len(indexed_files) * MODIFIED_CONFIRM_RATIO, MODIFIED_CONFIRM_MIN)
    if len(removed_files) > remove_thresh:
        msg = f"偵測到 {len(removed_files)} 個已索引音檔消失，超過 {MODIFIED_CONFIRM_RATIO:.0%}，為防止誤刪已停止（請手動執行 .bat 確認或加上 --force-delete）"
        if not _should_allow_bulk_change(f"⚠️ {msg}\n確定移除嗎？(y/N) ", force_delete=force_delete):
            _write_status(out_root, "error", msg, error=msg)
            print(msg, flush=True)
            return

    failed_files = sorted((current_set & known_scanned) - indexed_files)
    retry_files = _select_retry_failed_files(failed_files, old_stats, current_stats, retry_failed)

    modified_files: list[str] = []
    skipped_modified: set[str] = set()
    if old_stats is not None:
        modified_files = sorted(
            r for r in (current_set & indexed_files) if r in old_stats and _is_modified(old_stats[r], current_stats[r])
        )
        mod_thresh = max(len(indexed_files) * MODIFIED_CONFIRM_RATIO, MODIFIED_CONFIRM_MIN)
        if len(modified_files) > mod_thresh:
            msg = f"偵測到 {len(modified_files)} 個檔案修改時間變動超過 {MODIFIED_CONFIRM_RATIO:.0%}，已略過"
            if not _should_allow_bulk_change(f"⚠️ {msg}\n是否全部重算？(y/N) ", force_delete=force_delete):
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
        _write_status(out_root, "done", "索引已是最新狀態", 1, 1)
        print("✅ 索引已是最新狀態，無需更新！", flush=True)
        return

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
    ap.add_argument("--yes", action="store_true", help="非互動模式自動確認一般提示（不包含大量誤刪保護）")
    ap.add_argument("--force-delete", action="store_true", help="非互動模式下強制允許超過閾值的大量移除或重算")
    args = ap.parse_args()

    out_root = HERE / args.out
    if args.backfill == "clap2":
        _run_backfill_clap2(out_root)
    elif args.update:
        _run_update(out_root, auto_yes=args.yes, retry_failed=args.retry_failed, force_delete=args.force_delete)
    else:
        ap.error("請指定 --backfill clap2 或 --update")


if __name__ == "__main__":
    main()
