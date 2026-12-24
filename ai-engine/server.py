"""聲淵內建 AI 背景服務（純本機 JSON API，無瀏覽器介面）：
  - CLAP2-Large + GLAP 雙模白話搜尋（含遊戲音效詞庫、繁轉簡、關鍵字路徑加權、人聲抑制、雙模共識）
  - CLAP2-Large + GLAP + Dasheng 三模合力以音搜聲（支援 3 種權重配方、選區即時抽向量、人聲過濾）
  - 非同步載入索引與模型、一鍵觸發增量更新並自動熱重載
"""
import argparse
import gc
import hashlib
import json
import os
import re
import subprocess
import sys
import threading
import time
import warnings
from pathlib import Path

import numpy as np
import torch
from flask import Flask, jsonify, request

from engine_core import (
    _ACTIVE_CONFIG,
    ALL_MODELS,
    APP_MODE,
    CLAP2_MODEL,
    HERE,
    INDEX_DIR,
    LIBRARIES,
    PORT,
    VO_REGEX,
    Clap2Model,
    DashengModel,
    GlapModel,
    expand_query,
    l2_normalize,
    limit_gpu_memory,
    load_audio_clips_multi_sr,
    load_audio_region_multi_sr,
    missing_models,
    parse_clip_id,
    reload_libraries,
    strip_prefix,
    to_full_path as _to_full_path,
    to_rel_path as _to_rel_path,
)

SIMILAR_MODES = {
    "balanced": {"label": "均衡合力 (40% Dasheng + 35% CLAP2 + 25% GLAP)", "weights": {"dasheng": 0.40, "clap2": 0.35, "glap": 0.25}},
    "acoustic": {"label": "純聲學疊層 (60% Dasheng + 40% CLAP2)", "weights": {"dasheng": 0.60, "clap2": 0.40, "glap": 0.0}},
    "semantic": {"label": "同類事件語意 (55% CLAP2 + 45% GLAP)", "weights": {"dasheng": 0.0, "clap2": 0.55, "glap": 0.45}},
}

VO_REGEX_HASH = hashlib.sha1(VO_REGEX.pattern.encode("utf-8")).hexdigest()[:12]
_CAMEL_SPLIT_RE = re.compile(
    r"(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|(?<=[A-Za-z])(?=[0-9])|(?<=[0-9])(?=[A-Za-z])"
)
_ASCII_TOK_RE = re.compile(r"[a-z0-9]+")
_CJK_RE = re.compile(r"[\u4e00-\u9fff]")

app = Flask(__name__)

ENGINES: dict[str, dict] = {}
_ENGINE_LOCK = threading.RLock()
_MODEL_LOCK = threading.Lock()
_UPDATE_LOCK = threading.Lock()

_ACTIVE_INDEX_DIR = INDEX_DIR
_STATE = {
    "state": "loading",
    "message": "正在載入索引與 AI 模型…",
    "error": "",
    "clap2_ready": False,
    "models": [],
    "total_clips": 0,
    "unique_files": 0,
}
_UPDATE_PROC: subprocess.Popen | None = None
_UPDATE_STOP = False       # 使用者按了停止（受 _UPDATE_LOCK 保護）


def _get_vram_used_mb() -> int | None:
    if not torch.cuda.is_available():
        return None
    try:
        used = max(torch.cuda.memory_allocated(), torch.cuda.memory_reserved())
        return int(round(used / (1024 * 1024)))
    except Exception:
        return None


def _safe_int(val, default: int, lo: int, hi: int) -> int:
    try:
        return min(hi, max(lo, int(val)))
    except (TypeError, ValueError):
        return default


def _safe_float(val, default: float | None, lo: float | None = None, hi: float | None = None) -> float | None:
    if val is None or (isinstance(val, str) and not val.strip()):
        return default
    try:
        v = float(val)
    except (TypeError, ValueError):
        return default
    if lo is not None:
        v = max(lo, v)
    if hi is not None:
        v = min(hi, v)
    return v


def _extract_ascii_tokens(text: str) -> set[str]:
    toks = set(_ASCII_TOK_RE.findall(text.lower()))
    camel = _CAMEL_SPLIT_RE.sub(" ", text).lower()
    toks.update(_ASCII_TOK_RE.findall(camel))
    return toks


def _token_variants(tok: str) -> list[str]:
    vars_list = [tok]
    if len(tok) >= 3 and tok.isalpha():
        vars_list.append(tok + "s")
        if tok.endswith(("s", "x", "z", "ch", "sh")):
            vars_list.append(tok + "es")
        elif tok.endswith("y") and len(tok) >= 4 and tok[-2] not in "aeiou":
            vars_list.append(tok[:-1] + "ies")
        if len(tok) >= 4 and tok.endswith("s") and not tok.endswith("ss"):
            vars_list.append(tok[:-1])
        if len(tok) >= 5 and tok.endswith("es"):
            vars_list.append(tok[:-2])
        if len(tok) >= 5 and tok.endswith("ies"):
            vars_list.append(tok[:-3] + "y")
    return list(dict.fromkeys(vars_list))


def _build_path_metadata(d: Path, raw_paths: list[str]) -> dict:
    base_paths: list[str] = []
    clip_meta: list[tuple[float | None, float | None]] = []
    raw_to_idx: dict[str, int] = {}
    base_to_indices: dict[str, list[int]] = {}
    u_file_to_uidx: dict[str, int] = {}
    n_unique = 0
    u_cjk_paths: list[tuple[int, str, str]] = []
    fname_tmp: dict[str, list[int]] = {}
    folder_tmp: dict[str, list[int]] = {}
    clip_to_ufile = np.empty(len(raw_paths), dtype=np.int32)

    for idx, cid in enumerate(raw_paths):
        bp, s_sec, e_sec = parse_clip_id(cid)
        base_paths.append(bp)
        clip_meta.append((s_sec, e_sec))
        raw_to_idx[cid] = idx
        base_to_indices.setdefault(bp, []).append(idx)

        uidx = u_file_to_uidx.get(bp)
        if uidx is None:
            uidx = n_unique
            n_unique += 1
            u_file_to_uidx[bp] = uidx
            shown = strip_prefix(bp)
            folder_raw, fname_raw = os.path.split(shown)
            folder_l, fname_l = folder_raw.lower(), fname_raw.lower()
            for tok in _extract_ascii_tokens(fname_raw):
                fname_tmp.setdefault(tok, []).append(uidx)
            for tok in _extract_ascii_tokens(folder_raw):
                folder_tmp.setdefault(tok, []).append(uidx)
            if _CJK_RE.search(shown):
                u_cjk_paths.append((uidx, folder_l, fname_l))
        clip_to_ufile[idx] = uidx

    fname_token_idx = {t: np.array(idxs, dtype=np.int32) for t, idxs in fname_tmp.items()}
    folder_token_idx = {t: np.array(idxs, dtype=np.int32) for t, idxs in folder_tmp.items()}

    vo_cache = d / "vo_mask.npy"
    vo_meta = d / "vo_mask.meta"
    vo_mask = None
    if vo_cache.exists() and vo_meta.exists():
        try:
            if vo_meta.read_text(encoding="utf-8").strip() == VO_REGEX_HASH:
                loaded_vo = np.load(vo_cache)
                if loaded_vo.shape == (len(raw_paths),) and loaded_vo.dtype == np.bool_:
                    vo_mask = loaded_vo
        except Exception:
            vo_mask = None
    if vo_mask is None:
        u_vo = np.array([bool(VO_REGEX.search(strip_prefix(bp))) for bp in u_file_to_uidx.keys()], dtype=bool)
        vo_mask = u_vo[clip_to_ufile] if len(raw_paths) else np.zeros(0, dtype=bool)
        try:
            vo_tmp = d / "vo_mask.npy.tmp"
            with open(vo_tmp, "wb") as f:
                np.save(f, vo_mask)
            os.replace(vo_tmp, vo_cache)
            meta_tmp = d / "vo_mask.meta.tmp"
            meta_tmp.write_text(VO_REGEX_HASH, encoding="utf-8")
            os.replace(meta_tmp, vo_meta)
        except Exception:
            pass

    base_lower_to_path = {bp.lower(): bp for bp in base_to_indices}

    return {
        "raw_paths": raw_paths,
        "base_paths": base_paths,
        "clip_meta": clip_meta,
        "raw_to_idx": raw_to_idx,
        "base_to_indices": base_to_indices,
        "base_lower_to_path": base_lower_to_path,
        "fname_token_idx": fname_token_idx,
        "folder_token_idx": folder_token_idx,
        "u_cjk_paths": u_cjk_paths,
        "clip_to_ufile": clip_to_ufile,
        "vo_mask": vo_mask,
        "n_unique": n_unique,
    }


# 每塊 16,384 列（1024 維 float32 約 64 MB 暫存），避免將數 GB float16 mmap 全量常駐轉 float32
EMB_CHUNK_ROWS = 16384


def _close_engine_mmaps(engines_map: dict[str, dict]) -> None:
    for e in engines_map.values():
        emb = e.get("emb")
        mm = getattr(emb, "_mmap", None)
        if mm is not None:
            try:
                mm.close()
            except Exception:
                pass


def _is_emb_unit_normalized(emb: np.ndarray) -> bool:
    n = emb.shape[0]
    if n == 0:
        return True
    if n <= 256:
        sample = np.asarray(emb, dtype=np.float32)
    else:
        head = np.asarray(emb[:128], dtype=np.float32)
        tail = np.asarray(emb[-128:], dtype=np.float32)
        sample = np.concatenate((head, tail), axis=0)
    norms = np.linalg.norm(sample, axis=1)
    nz = norms[norms > 1e-6]
    if nz.size == 0:
        return True
    return bool(nz.min() >= 0.995 and nz.max() <= 1.005)


def _as_torch_readonly(arr: np.ndarray) -> torch.Tensor:
    view = arr if arr.flags["C_CONTIGUOUS"] else np.ascontiguousarray(arr)
    with warnings.catch_warnings():
        warnings.filterwarnings("ignore", message=".*not writable.*")
        return torch.from_numpy(view)


def _chunked_dot(
    emb: np.ndarray,
    vec: np.ndarray,
    is_unit: bool = True,
    chunk_rows: int = EMB_CHUNK_ROWS,
) -> np.ndarray:
    n = emb.shape[0]
    if n == 0:
        return np.empty(0, dtype=np.float32)
    q = np.ascontiguousarray(vec, dtype=np.float32)
    qt = torch.from_numpy(q)
    # 僅在查詢當下臨時包裝 memmap，避免常駐參考導致 Windows 無法釋放檔案控制代碼
    mm_t = _as_torch_readonly(emb)
    out = np.empty(n, dtype=np.float32)
    out_t = torch.from_numpy(out)
    buf = torch.empty((min(n, chunk_rows), emb.shape[1]), dtype=torch.float32)
    with torch.no_grad():
        for s in range(0, n, chunk_rows):
            e = min(n, s + chunk_rows)
            cur = buf[: e - s]
            cur.copy_(mm_t[s:e])
            if not is_unit:
                cur.div_(cur.norm(dim=1, keepdim=True).clamp_min_(1e-12))
            torch.mv(cur, qt, out=out_t[s:e])
    return out


def _chunked_max_dot(
    emb: np.ndarray,
    mat_t: np.ndarray,
    is_unit: bool = True,
    chunk_rows: int = EMB_CHUNK_ROWS,
) -> np.ndarray:
    n = emb.shape[0]
    if n == 0:
        return np.empty(0, dtype=np.float32)
    mt = torch.from_numpy(np.ascontiguousarray(mat_t, dtype=np.float32))
    mm_t = _as_torch_readonly(emb)
    out = np.empty(n, dtype=np.float32)
    out_t = torch.from_numpy(out)
    buf = torch.empty((min(n, chunk_rows), emb.shape[1]), dtype=torch.float32)
    with torch.no_grad():
        for s in range(0, n, chunk_rows):
            e = min(n, s + chunk_rows)
            cur = buf[: e - s]
            cur.copy_(mm_t[s:e])
            if not is_unit:
                cur.div_(cur.norm(dim=1, keepdim=True).clamp_min_(1e-12))
            out_t[s:e] = torch.mm(cur, mt).max(dim=1).values
    return out


def _unload_engines():
    with _ENGINE_LOCK:
        _close_engine_mmaps(ENGINES)
        ENGINES.clear()
    gc.collect()
    if torch.cuda.is_available():
        torch.cuda.empty_cache()


def _load_engines_sync(index_dir: str):
    limit_gpu_memory()
    _unload_engines()
    _STATE.update({"state": "loading", "message": "正在載入索引與 AI 模型…", "error": "", "clap2_ready": False, "models": []})

    try:
        idx_root = HERE / index_dir
        if APP_MODE:
            missing = missing_models()
            if missing:
                _STATE.update({"state": "no_models", "message": f"缺少 AI 模型：{'、'.join(missing)}"})
                return
            if not any((idx_root / m / "embeddings.npy").exists() for m in ALL_MODELS):
                _STATE.update({"state": "no_index", "message": "尚未建立 AI 索引"})
                return
        shared_meta = None
        shared_paths_sha1 = None
        loaded: dict[str, dict] = {}

        # 先載 glap → dasheng（共用骨幹）→ clap2
        load_order = ("glap", "dasheng", "clap2")
        for name in load_order:
            d = idx_root / name
            if not (d / "embeddings.npy").exists() or not (d / "paths.json").exists():
                continue

            _STATE["message"] = f"正在載入 {name.upper()} 索引與模型…"
            emb = np.load(d / "embeddings.npy", mmap_mode="r")
            emb_is_unit = _is_emb_unit_normalized(emb)

            cur_bytes = (d / "paths.json").read_bytes()
            cur_sha1 = hashlib.sha1(cur_bytes).digest()
            if shared_meta is not None and cur_sha1 == shared_paths_sha1:
                meta = shared_meta
            else:
                raw_paths = json.loads(cur_bytes.decode("utf-8"))
                meta = _build_path_metadata(d, raw_paths)
                if shared_meta is None:
                    shared_meta = meta
                    shared_paths_sha1 = cur_sha1
            del cur_bytes

            model = None
            speech_sims = None
            if name == "glap":
                model = GlapModel(device="cuda" if torch.cuda.is_available() else "cpu", half_text=True)
            elif name == "dasheng":
                glap_m = loaded["glap"]["model"] if "glap" in loaded else None
                model = DashengModel(device="cuda" if torch.cuda.is_available() else "cpu", shared_glap=glap_m)
            elif name == "clap2":
                model = Clap2Model(device="cuda" if torch.cuda.is_available() else "cpu", half_text=True, hub_id=CLAP2_MODEL)

            if name in ("clap2", "glap"):
                sp_file = d / "speech_sims.npy"
                if sp_file.exists():
                    try:
                        sp = np.load(sp_file)
                        if sp.shape == (len(emb),):
                            speech_sims = sp.astype(np.float32, copy=False)
                    except Exception:
                        speech_sims = None
                if speech_sims is None and model is not None:
                    anchors = model.get_speech_anchors()
                    speech_sims = _chunked_max_dot(emb, anchors.T, is_unit=emb_is_unit)
                    try:
                        sp_tmp = d / "speech_sims.npy.tmp"
                        with open(sp_tmp, "wb") as f:
                            np.save(f, speech_sims)
                        os.replace(sp_tmp, sp_file)
                    except Exception:
                        pass

            loaded[name] = {
                "emb": emb,
                "emb_is_unit": emb_is_unit,
                "model": model,
                "speech_sims": speech_sims,
                **meta,
            }

        if not loaded:
            raise RuntimeError(f"在 {idx_root} 找不到任何可用模型索引")

        with _ENGINE_LOCK:
            ENGINES.clear()
            ENGINES.update(loaded)
            first = next(iter(ENGINES.values()))
            _STATE["models"] = [m for m in ALL_MODELS if m in ENGINES]
            _STATE["clap2_ready"] = "clap2" in ENGINES
            _STATE["total_clips"] = len(first["raw_paths"])
            _STATE["unique_files"] = first["n_unique"]
            _STATE["state"] = "ready"
            _STATE["message"] = (
                f"就緒（{_STATE['unique_files']:,} 音檔 / {_STATE['total_clips']:,} 片段）"
                if _STATE["clap2_ready"]
                else "就緒（待補建 CLAP2，目前由 GLAP+Dasheng 運行）"
            )
            _STATE["error"] = ""
    except Exception as ex:
        if "loaded" in locals():
            _close_engine_mmaps(loaded)
        _STATE["state"] = "error"
        _STATE["error"] = str(ex)
        _STATE["message"] = f"AI 引擎載入失敗：{ex}"


def _lookup_token_set(token_idx: dict[str, np.ndarray], tok: str) -> np.ndarray:
    sets = [token_idx[v] for v in _token_variants(tok) if v in token_idx]
    if not sets:
        return np.empty(0, dtype=np.int32)
    if len(sets) == 1:
        return sets[0]
    return np.unique(np.concatenate(sets))


def _intersect_sorted(arrays: list[np.ndarray]) -> np.ndarray:
    if not arrays or any(a.size == 0 for a in arrays):
        return np.empty(0, dtype=np.int32)
    res = arrays[0]
    for a in arrays[1:]:
        res = np.intersect1d(res, a, assume_unique=True)
        if res.size == 0:
            break
    return res


def _union_sorted(a: np.ndarray, b: np.ndarray) -> np.ndarray:
    if a.size == 0:
        return b
    if b.size == 0:
        return a
    return np.union1d(a, b)


def _compute_keyword_boost(
    n_unique: int,
    fname_token_idx: dict[str, np.ndarray],
    folder_token_idx: dict[str, np.ndarray],
    u_cjk_paths: list[tuple[int, str, str]],
    clip_to_ufile: np.ndarray,
    keywords: list[str],
    max_boost: float,
) -> np.ndarray:
    n_clips = len(clip_to_ufile)
    if not keywords or max_boost <= 0 or n_unique == 0:
        return np.zeros(n_clips, dtype=np.float32)

    u_boosts = np.zeros(n_unique, dtype=np.float32)
    for kw in keywords:
        if _CJK_RE.search(kw):
            kw_l = kw.lower()
            for uidx, folder_l, fname_l in u_cjk_paths:
                if kw_l in fname_l:
                    u_boosts[uidx] += 0.12
                elif kw_l in folder_l:
                    u_boosts[uidx] += 0.08
            continue
        toks = _ASCII_TOK_RE.findall(kw.lower())
        if not toks:
            continue
        if len(toks) == 1:
            f_hits = _lookup_token_set(fname_token_idx, toks[0])
            d_hits = _lookup_token_set(folder_token_idx, toks[0])
        else:
            f_parts = [_lookup_token_set(fname_token_idx, t) for t in toks]
            f_hits = _intersect_sorted(f_parts)
            both_parts = [_union_sorted(fp, _lookup_token_set(folder_token_idx, t)) for fp, t in zip(f_parts, toks)]
            d_hits = _intersect_sorted(both_parts)
        if f_hits.size:
            u_boosts[f_hits] += 0.12
        if d_hits.size:
            d_only = np.setdiff1d(d_hits, f_hits, assume_unique=True) if f_hits.size else d_hits
            if d_only.size:
                u_boosts[d_only] += 0.08
    np.minimum(u_boosts, max_boost, out=u_boosts)
    return u_boosts[clip_to_ufile]


def _compute_speech_penalty(
    model_name: str,
    vec_sims: np.ndarray,
    speech_sims: np.ndarray | None,
    neg_weight: float,
) -> np.ndarray:
    if neg_weight <= 0 or speech_sims is None:
        return np.zeros_like(vec_sims)
    if model_name == "clap2":
        base_thresh, dom_margin = 0.23, 0.02
    else:
        base_thresh, dom_margin = 0.04, 0.01
    excess = np.maximum(0.0, speech_sims - base_thresh)
    is_speech_dom = (speech_sims > base_thresh) & (speech_sims > (vec_sims + dom_margin))
    return (neg_weight * excess + np.where(is_speech_dom, 0.20 * neg_weight, 0.0)).astype(np.float32)


def _zscore_valid(arr: np.ndarray, exclude_mask: np.ndarray | None) -> tuple[np.ndarray, float]:
    if exclude_mask is not None and exclude_mask.shape == arr.shape:
        valid = ~exclude_mask
        sub = arr[valid] if np.any(valid) else arr
    else:
        sub = arr
    if sub.size == 0:
        return arr.astype(np.float32, copy=False), 1.0
    mean = float(sub.mean())
    std = float(sub.std())
    if std < 1e-8:
        std = 1.0
    return ((arr - mean) / std).astype(np.float32), std


def _top_unique_file_indices(total_scores: np.ndarray, base_paths: list[str], k: int) -> list[tuple[str, int]]:
    n_total = len(total_scores)
    if n_total == 0:
        return []
    cand_n = min(n_total, max(k * 15, 450))
    if cand_n < n_total:
        top_cand = np.argpartition(-total_scores, cand_n - 1)[:cand_n]
        top_order = top_cand[np.argsort(-total_scores[top_cand])]
    else:
        top_order = np.argsort(-total_scores)
    seen = set()
    top_files = []
    for idx in top_order:
        i = int(idx)
        if float(total_scores[i]) <= -1e8:
            break
        bp = base_paths[i]
        if APP_MODE and not _to_full_path(bp):
            continue     # 已移出聲淵、但使用者選擇保留索引的庫
        if bp not in seen:
            seen.add(bp)
            top_files.append((bp, i))
            if len(top_files) >= k:
                break
    return top_files


def _decode_audio_for_vectors(full_path: str, start_sec: float | None = None, end_sec: float | None = None):
    if start_sec is not None or end_sec is not None:
        return load_audio_region_multi_sr(full_path, start_sec, end_sec, srs=(32000, 16000))
    clips = load_audio_clips_multi_sr(full_path, srs=(48000, 32000, 16000), max_clips=1)
    return clips[0]["wavs"] if clips else None


def _embed_decoded_wavs(wavs_sr) -> dict[str, np.ndarray]:
    if not wavs_sr:
        return {}
    vecs: dict[str, np.ndarray] = {}
    with _MODEL_LOCK:
        if "clap2" in ENGINES and ENGINES["clap2"]["model"] is not None:
            vecs["clap2"] = ENGINES["clap2"]["model"].embed_audio([wavs_sr[32000]])[0]
        if "glap" in ENGINES and ENGINES["glap"]["model"] is not None:
            g_emb, d_emb = ENGINES["glap"]["model"].embed_audio_both([wavs_sr[16000]])
            vecs["glap"] = g_emb[0]
            if "dasheng" in ENGINES:
                vecs["dasheng"] = d_emb[0]
        elif "dasheng" in ENGINES and ENGINES["dasheng"]["model"] is not None:
            vecs["dasheng"] = ENGINES["dasheng"]["model"].embed_audio([wavs_sr[16000]])[0]
    return vecs


def _compute_vectors_from_file(full_path: str, start_sec: float | None = None, end_sec: float | None = None) -> dict[str, np.ndarray]:
    wavs_sr = _decode_audio_for_vectors(full_path, start_sec, end_sec)
    if not wavs_sr:
        return {}
    return _embed_decoded_wavs(wavs_sr)


def _run_ensemble_similarity(q_vecs: dict[str, np.ndarray], mode: str, k: int, exclude_vo: bool, self_rel_path: str | None) -> dict:
    mode_cfg = SIMILAR_MODES.get(mode, SIMILAR_MODES["balanced"])
    raw_weights = mode_cfg["weights"]
    active_weights = {m: w for m, w in raw_weights.items() if w > 0 and m in q_vecs and m in ENGINES}
    if not active_weights:
        active_weights = {m: 1.0 for m in q_vecs if m in ENGINES}
    if not active_weights:
        return {"hits": [], "used_weights": {}}
    w_sum = sum(active_weights.values()) or 1.0
    norm_weights = {m: w / w_sum for m, w in active_weights.items()}

    active_names = list(norm_weights.keys())
    first_e = ENGINES[active_names[0]]
    ref_raw_paths = first_e["raw_paths"]
    is_aligned = all(
        (ENGINES[m]["raw_paths"] is ref_raw_paths or ENGINES[m]["raw_paths"] == ref_raw_paths)
        for m in active_names[1:]
    )

    raw_sims: dict[str, np.ndarray] = {}
    z_sims: dict[str, np.ndarray] = {}
    model_stds: dict[str, float] = {}
    excl_mask = first_e["vo_mask"] if exclude_vo else None

    for m in active_names:
        e = ENGINES[m]
        qv = l2_normalize(q_vecs[m])
        sims = _chunked_dot(e["emb"], qv, is_unit=e.get("emb_is_unit", True))
        raw_sims[m] = sims
        m_mask = excl_mask if is_aligned else (e["vo_mask"] if exclude_vo else None)
        z_arr, std_val = _zscore_valid(sims, m_mask)
        z_sims[m] = z_arr
        model_stds[m] = std_val

    if is_aligned:
        fused = np.zeros(len(ref_raw_paths), dtype=np.float32)
        for m, w in norm_weights.items():
            fused += w * z_sims[m]
        if exclude_vo:
            pen_list = []
            for m in ("clap2", "glap"):
                if m not in ENGINES:
                    continue
                sp = ENGINES[m].get("speech_sims")
                if sp is None or len(sp) != len(ref_raw_paths):
                    continue
                if m in raw_sims:
                    pen = _compute_speech_penalty(m, raw_sims[m], sp, neg_weight=0.8)
                    pen_list.append((pen / model_stds[m]).astype(np.float32))
                else:
                    base_t = 0.23 if m == "clap2" else 0.04
                    scale = 0.12 if m == "clap2" else 0.085
                    excess = np.maximum(0.0, sp - base_t)
                    pen_z = (0.8 * excess + np.where(sp > base_t + 0.05, 0.16, 0.0)) / scale
                    pen_list.append(pen_z.astype(np.float32))
            if pen_list:
                fused -= np.mean(pen_list, axis=0)
        if excl_mask is not None:
            fused = np.where(excl_mask, -1e9, fused)
        if self_rel_path:
            for c_idx in first_e["base_to_indices"].get(self_rel_path, []):
                fused[c_idx] = -1e9
        top_files = _top_unique_file_indices(fused, first_e["base_paths"], k)
    else:
        lead = active_names[0]
        fused = z_sims[lead].copy()
        if excl_mask is not None:
            fused = np.where(excl_mask, -1e9, fused)
        if self_rel_path:
            for c_idx in first_e["base_to_indices"].get(self_rel_path, []):
                fused[c_idx] = -1e9
        top_files = _top_unique_file_indices(fused, first_e["base_paths"], k)

    hits = []
    for bp, best_idx in top_files:
        s_sec, e_sec = first_e["clip_meta"][best_idx]
        hits.append({
            "rel_path": bp,
            "full_path": _to_full_path(bp),
            "start": s_sec,
            "end": e_sec,
            "score": float(fused[best_idx]),
            "consensus": False,
            "models": {m: round(float(raw_sims[m][best_idx]), 3) for m in active_names},
        })
    return {"hits": hits, "used_weights": {m: round(w, 2) for m, w in norm_weights.items()}}


_OFFLINE = {"at": 0.0, "roots": [], "busy": False}
_CONFIG_MTIME = 0.0


def _check_offline():
    try:
        _OFFLINE["roots"] = [r for _, r in list(LIBRARIES) if not os.path.isdir(r)]
        _OFFLINE["at"] = time.monotonic()
    finally:
        _OFFLINE["busy"] = False


def _refresh_libraries():
    """設定檔有變就重讀音效庫；連線檢查放背景，免得斷線的網路磁碟卡住狀態查詢。"""
    global _CONFIG_MTIME
    try:
        mtime = _ACTIVE_CONFIG.stat().st_mtime
        if mtime != _CONFIG_MTIME:
            reload_libraries()
            _CONFIG_MTIME = mtime
            _OFFLINE["at"] = 0.0
    except Exception:
        pass
    if not _OFFLINE["busy"] and time.monotonic() - _OFFLINE["at"] > 10:
        _OFFLINE["busy"] = True
        threading.Thread(target=_check_offline, daemon=True).start()


def _managed_status() -> dict:
    """聲淵管理模式才有的資訊：音效庫是否連接、已移除但仍有索引的庫、是否有未完成的進度。"""
    _refresh_libraries()
    root = HERE / _ACTIVE_INDEX_DIR
    current = dict(LIBRARIES)
    known: dict[str, str] = {}
    try:
        known = json.loads((root / "libraries.json").read_text(encoding="utf-8"))
    except Exception:
        pass
    return {
        "managed": True,
        "has_gpu": torch.cuda.is_available(),
        "resumable": (root / "_update_pending" / "plan.json").exists(),
        "offline_libraries": [r for r in _OFFLINE["roots"] if r in current.values()],
        "removed_libraries": [r for p, r in known.items() if p not in current],
    }


@app.get("/api/status")
def api_status():
    upd_file = HERE / _ACTIVE_INDEX_DIR / "_update_status.json"
    upd_info = None
    if upd_file.exists():
        try:
            upd_info = json.loads(upd_file.read_text(encoding="utf-8"))
        except Exception:
            upd_info = None
    return jsonify({
        **_STATE,
        "index_dir": _ACTIVE_INDEX_DIR,
        "lib_root": LIBRARIES[0][1] if LIBRARIES else "",
        "config_path": str(_ACTIVE_CONFIG),
        "vram_mb": _get_vram_used_mb(),
        "update_status": upd_info,
        **(_managed_status() if APP_MODE else {}),
    })


def _build_single_model_hits(
    model_name: str,
    e: dict,
    tot: np.ndarray,
    vec_sims: np.ndarray,
    kw_boosts: np.ndarray,
    k: int,
) -> list[dict]:
    top_indices = _top_unique_file_indices(tot, e["base_paths"], k)
    out = []
    for bp, best_idx in top_indices:
        s_sec, e_sec = e["clip_meta"][best_idx]
        out.append({
            "rel_path": bp,
            "full_path": _to_full_path(bp),
            "start": s_sec,
            "end": e_sec,
            "score": float(tot[best_idx]),
            "vec_score": float(vec_sims[best_idx]),
            "kw_boost": float(kw_boosts[best_idx]),
            "consensus": False,
            "models": {model_name: round(float(vec_sims[best_idx]), 3)},
        })
    return out


def _fuse_text_search_results(
    c_e: dict,
    g_e: dict,
    c_tuple: tuple,
    g_tuple: tuple,
    k: int,
    top_sets: dict[str, set[str]],
    to_full_path,
) -> list[dict]:
    """融合 CLAP2 與 GLAP 文字搜尋結果；索引未對齊時自動以 base_path 聯集融合避免錯位或 HTTP 500。"""
    c_tot, c_vec, c_kw, c_excl = c_tuple
    g_tot, g_vec, g_kw, g_excl = g_tuple
    consensus = top_sets.get("clap2", set()) & top_sets.get("glap", set())

    is_aligned = (
        len(c_tot) == len(g_tot)
        and (c_e["raw_paths"] is g_e["raw_paths"] or c_e["raw_paths"] == g_e["raw_paths"])
    )
    if is_aligned:
        z_c, _ = _zscore_valid(c_tot, c_excl)
        z_g, _ = _zscore_valid(g_tot, g_excl)
        fused = (0.5 * z_c + 0.5 * z_g).astype(np.float32)
        if c_excl is not None:
            fused = np.where(c_excl, -1e9, fused)
        if g_excl is not None and g_excl is not c_excl:
            fused = np.where(g_excl, -1e9, fused)
        top_fused = _top_unique_file_indices(fused, c_e["base_paths"], k)
        hits = []
        for bp, best_idx in top_fused:
            s_sec, e_sec = c_e["clip_meta"][best_idx]
            c_v = float(c_vec[best_idx])
            g_v = float(g_vec[best_idx])
            hits.append({
                "rel_path": bp,
                "full_path": to_full_path(bp),
                "start": s_sec,
                "end": e_sec,
                "score": float(fused[best_idx]),
                "vec_score": round(0.5 * (c_v + g_v), 4),
                "kw_boost": float(c_kw[best_idx]),
                "consensus": bp in consensus,
                "models": {"clap2": round(c_v, 3), "glap": round(g_v, 3)},
            })
        return hits

    # 未對齊退回路徑聯集融合（各自算 z-score 後依 base_path 對應）
    pool_k = max(k * 3, 200)
    z_c, _ = _zscore_valid(c_tot, c_excl)
    z_g, _ = _zscore_valid(g_tot, g_excl)
    c_best = {bp: idx for bp, idx in _top_unique_file_indices(z_c, c_e["base_paths"], pool_k)}
    g_best = {bp: idx for bp, idx in _top_unique_file_indices(z_g, g_e["base_paths"], pool_k)}
    all_bps = set(c_best.keys()) | set(g_best.keys())

    scored = []
    for bp in all_bps:
        ci = c_best.get(bp)
        gi = g_best.get(bp)
        if ci is not None and gi is not None:
            sc = 0.5 * float(z_c[ci]) + 0.5 * float(z_g[gi])
            c_v = float(c_vec[ci])
            g_v = float(g_vec[gi])
            s_sec, e_sec = c_e["clip_meta"][ci]
            kw_b = float(c_kw[ci])
            vec_sc = round(0.5 * (c_v + g_v), 4)
            models_dict = {"clap2": round(c_v, 3), "glap": round(g_v, 3)}
        elif ci is not None:
            sc = 0.5 * float(z_c[ci]) - 0.5
            c_v = float(c_vec[ci])
            s_sec, e_sec = c_e["clip_meta"][ci]
            kw_b = float(c_kw[ci])
            vec_sc = round(c_v, 4)
            models_dict = {"clap2": round(c_v, 3)}
        else:
            sc = 0.5 * float(z_g[gi]) - 0.5
            g_v = float(g_vec[gi])
            s_sec, e_sec = g_e["clip_meta"][gi]
            kw_b = float(g_kw[gi])
            vec_sc = round(g_v, 4)
            models_dict = {"glap": round(g_v, 3)}
        scored.append((sc, bp, s_sec, e_sec, vec_sc, kw_b, models_dict))

    scored.sort(key=lambda x: x[0], reverse=True)
    return [
        {
            "rel_path": bp,
            "full_path": to_full_path(bp),
            "start": s_sec,
            "end": e_sec,
            "score": float(sc),
            "vec_score": vec_sc,
            "kw_boost": kw_b,
            "consensus": bp in consensus,
            "models": models_dict,
        }
        for sc, bp, s_sec, e_sec, vec_sc, kw_b, models_dict in scored[:k]
    ]


@app.get("/api/search")
def api_search():
    if _STATE["state"] != "ready":
        return jsonify({"error": _STATE["message"], "state": _STATE["state"], "hits": []}), 503

    q = request.args.get("q", "").strip()
    k = _safe_int(request.args.get("k", 100), 100, 1, 300)
    exclude_vo = request.args.get("exclude_vo", "1") == "1"
    kw_weight = _safe_float(request.args.get("kw_weight"), 0.30, 0.0, 2.0)
    neg_weight = _safe_float(request.args.get("neg_weight"), 1.0, 0.0, 5.0)
    if kw_weight is None:
        kw_weight = 0.30
    if neg_weight is None:
        neg_weight = 1.0
    if not q:
        return jsonify({"hits": [], "query_info": {}})

    q_info = expand_query(q)
    keywords = q_info["keywords"]

    with _ENGINE_LOCK:
        if _STATE["state"] != "ready" or not ENGINES:
            return jsonify({"error": _STATE["message"], "state": _STATE["state"], "hits": []}), 503
        text_models = [m for m in ("clap2", "glap") if m in ENGINES and ENGINES[m]["model"] is not None]
        if not text_models:
            return jsonify({"error": "無可用文字檢索模型", "hits": []}), 503

        shared_kw = None
        shared_u_ref = None
        per_model = {}
        top_sets: dict[str, set[str]] = {}

        for m in text_models:
            e = ENGINES[m]
            with _MODEL_LOCK:
                t_vec = e["model"].embed_text([q], pre_expanded=[q_info])[0]
            t_vec = l2_normalize(t_vec)
            vec_sims = _chunked_dot(e["emb"], t_vec, is_unit=e.get("emb_is_unit", True))

            if shared_kw is not None and e["fname_token_idx"] is shared_u_ref:
                kw_boosts = shared_kw
            else:
                kw_boosts = _compute_keyword_boost(
                    e["n_unique"],
                    e["fname_token_idx"],
                    e["folder_token_idx"],
                    e["u_cjk_paths"],
                    e["clip_to_ufile"],
                    keywords,
                    max_boost=kw_weight,
                )
                shared_kw = kw_boosts
                shared_u_ref = e["fname_token_idx"]

            if exclude_vo:
                sp_pen = _compute_speech_penalty(m, vec_sims, e["speech_sims"], neg_weight)
                tot = vec_sims + kw_boosts - sp_pen
                excl = e["vo_mask"]
            else:
                tot = vec_sims + kw_boosts
                excl = None

            if excl is not None:
                tot = np.where(excl, -1e9, tot)

            per_model[m] = (tot, vec_sims, kw_boosts, excl)
            top_sets[m] = {bp for bp, _ in _top_unique_file_indices(tot, e["base_paths"], min(k, 80))}

        clap2_hits = (
            _build_single_model_hits("clap2", ENGINES["clap2"], *per_model["clap2"][:3], k)
            if "clap2" in per_model else []
        )
        glap_hits = (
            _build_single_model_hits("glap", ENGINES["glap"], *per_model["glap"][:3], k)
            if "glap" in per_model else []
        )

        if "clap2" in per_model and "glap" in per_model:
            hits = _fuse_text_search_results(
                ENGINES["clap2"],
                ENGINES["glap"],
                per_model["clap2"],
                per_model["glap"],
                k,
                top_sets,
                _to_full_path,
            )
        else:
            only_m = text_models[0]
            e = ENGINES[only_m]
            tot, vec_sims, kw_b, _ = per_model[only_m]
            top_only = _top_unique_file_indices(tot, e["base_paths"], k)
            hits = []
            for bp, best_idx in top_only:
                s_sec, e_sec = e["clip_meta"][best_idx]
                hits.append({
                    "rel_path": bp,
                    "full_path": _to_full_path(bp),
                    "start": s_sec,
                    "end": e_sec,
                    "score": float(tot[best_idx]),
                    "vec_score": float(vec_sims[best_idx]),
                    "kw_boost": float(kw_b[best_idx]),
                    "consensus": False,
                    "models": {only_m: round(float(vec_sims[best_idx]), 3)},
                })

    return jsonify({
        "hits": hits,
        "clap2_hits": clap2_hits,
        "glap_hits": glap_hits,
        "query_info": q_info,
        "models_used": text_models,
    })


@app.get("/api/similar")
def api_similar():
    if _STATE["state"] != "ready":
        return jsonify({"error": _STATE["message"], "hits": []}), 503

    path = request.args.get("path", "").strip()
    start_str = request.args.get("start", "").strip()
    end_str = request.args.get("end", "").strip()
    mode = request.args.get("mode", "balanced").strip()
    k = _safe_int(request.args.get("k", 100), 100, 1, 300)
    exclude_vo = request.args.get("exclude_vo", "1") == "1"
    if not path:
        return jsonify({"error": "missing path", "hits": []}), 400

    start_sec = _safe_float(start_str, None)
    end_sec = _safe_float(end_str, None)

    rel = _to_rel_path(path)
    q_vecs: dict[str, np.ndarray] = {}
    need_decode = False

    with _ENGINE_LOCK:
        if _STATE["state"] != "ready" or not ENGINES:
            return jsonify({"error": _STATE["message"], "hits": []}), 503
        if rel is not None and start_sec is None and end_sec is None:
            for m, e in ENGINES.items():
                idxs = e["base_to_indices"].get(rel)
                if not idxs:
                    hit_bp = e["base_lower_to_path"].get(rel.lower())
                    idxs = e["base_to_indices"].get(hit_bp) if hit_bp else None
                    if hit_bp:
                        rel = hit_bp
                if idxs:
                    q_vecs[m] = np.array(e["emb"][idxs[0]], dtype=np.float32, copy=True)
        elif rel is not None and start_sec is not None and end_sec is not None:
            cid = f"{rel}#t={start_sec:.2f},{end_sec:.2f}"
            for m, e in ENGINES.items():
                if cid in e["raw_to_idx"]:
                    q_vecs[m] = np.array(e["emb"][e["raw_to_idx"][cid]], dtype=np.float32, copy=True)
        need_decode = len(q_vecs) < len(ENGINES)
        if not need_decode:
            if not q_vecs:
                return jsonify({"error": "無法讀取或計算此音檔的特徵向量", "hits": []}), 422
            res = _run_ensemble_similarity(q_vecs, mode, k, exclude_vo, rel)
            return jsonify(res)

    # 鎖外執行磁碟與 ffmpeg 解碼，避免長時間阻塞其他 AI 請求
    wavs_sr = None
    full_path = path if os.path.isabs(path) else _to_full_path(path)
    if os.path.exists(full_path):
        wavs_sr = _decode_audio_for_vectors(full_path, start_sec, end_sec)

    with _ENGINE_LOCK:
        if _STATE["state"] != "ready" or not ENGINES:
            return jsonify({"error": _STATE["message"], "hits": []}), 503
        if wavs_sr:
            computed = _embed_decoded_wavs(wavs_sr)
            for m, v in computed.items():
                q_vecs.setdefault(m, v)
        if not q_vecs:
            return jsonify({"error": "無法讀取或計算此音檔的特徵向量", "hits": []}), 422
        res = _run_ensemble_similarity(q_vecs, mode, k, exclude_vo, rel)
    return jsonify(res)


@app.post("/api/similar_selection")
def api_similar_selection():
    if _STATE["state"] != "ready":
        return jsonify({"error": _STATE["message"], "hits": []}), 503

    data = request.get_json(silent=True) or {}
    file_path = str(data.get("file_path", "")).strip()
    start_sec = _safe_float(data.get("start_sec"), None)
    end_sec = _safe_float(data.get("end_sec"), None)
    mode = str(data.get("mode", "balanced")).strip()
    k = _safe_int(data.get("k", 100), 100, 1, 300)
    exclude_vo = bool(data.get("exclude_vo", True))
    if not file_path or not os.path.exists(file_path):
        return jsonify({"error": "音檔不存在", "hits": []}), 400

    # 鎖外執行選區 ffmpeg 解碼
    wavs_sr = _decode_audio_for_vectors(file_path, start_sec, end_sec)
    if not wavs_sr:
        return jsonify({"error": "選區太短或無法解碼", "hits": []}), 422

    with _ENGINE_LOCK:
        if _STATE["state"] != "ready" or not ENGINES:
            return jsonify({"error": _STATE["message"], "hits": []}), 503
        q_vecs = _embed_decoded_wavs(wavs_sr)
        if not q_vecs:
            return jsonify({"error": "選區太短或無法解碼", "hits": []}), 422
        rel = _to_rel_path(file_path)
        res = _run_ensemble_similarity(q_vecs, mode, k, exclude_vo, rel)
    return jsonify(res)


def _run_update_background(extra_args: list[str]):
    global _UPDATE_PROC
    upd_err = ""
    try:
        _STATE["message"] = "正在釋放顯存並執行增量更新…"
        _unload_engines()
        py_exe = sys.executable
        cmd = [py_exe, "-u", "-W", "ignore", str(HERE / "index.py"), "--update", "--out", _ACTIVE_INDEX_DIR, "--yes", *extra_args]
        with _UPDATE_LOCK:
            proc = None if _UPDATE_STOP else subprocess.Popen(cmd, cwd=str(HERE), stdin=subprocess.DEVNULL)
            _UPDATE_PROC = proc
        rc = proc.wait() if proc is not None else 0
        with _UPDATE_LOCK:
            _UPDATE_PROC = None
            stopped = _UPDATE_STOP
        if stopped:
            _write_update_status("stopped", "已停止，下次會從中斷處繼續")
        elif rc != 0:
            upd_err = f"index.py 結束碼 {rc}"
        _load_engines_sync(_ACTIVE_INDEX_DIR)
        if upd_err and _STATE["state"] == "ready":
            _STATE["error"] = upd_err
            _STATE["message"] = f"{_STATE['message']}（上次增量更新失敗：{upd_err}）"
    except Exception as ex:
        with _UPDATE_LOCK:
            _UPDATE_PROC = None
        _STATE["state"] = "error"
        _STATE["error"] = str(ex)


def _write_update_status(state: str, message: str):
    path = HERE / _ACTIVE_INDEX_DIR / "_update_status.json"
    try:
        path.write_text(json.dumps({"state": state, "message": message}, ensure_ascii=False), encoding="utf-8")
    except Exception:
        pass


@app.post("/api/update/stop")
def api_update_stop():
    global _UPDATE_STOP
    with _UPDATE_LOCK:
        if _STATE["state"] != "updating":
            return jsonify({"ok": False})
        _UPDATE_STOP = True
        _STATE["message"] = "正在停止…"
        if _UPDATE_PROC is not None and _UPDATE_PROC.poll() is None:
            _UPDATE_PROC.terminate()
    return jsonify({"ok": True})


@app.post("/api/update/start")
def api_update_start():
    global _UPDATE_STOP
    opts = request.get_json(silent=True) or {}
    extra_args = [flag for key, flag in (("force", "--force-delete"), ("purge_removed", "--purge-removed")) if opts.get(key) is True]
    with _UPDATE_LOCK:
        if _UPDATE_PROC is not None and _UPDATE_PROC.poll() is None:
            return jsonify({"started": False, "message": "增量更新已在執行中"})
        if _STATE["state"] in ("loading", "updating"):
            msg = "模型載入中，請稍後再更新" if _STATE["state"] == "loading" else "增量更新已在執行中"
            return jsonify({"started": False, "message": msg})
        if _STATE["state"] == "no_models":
            return jsonify({"started": False, "message": _STATE["message"]})
        if APP_MODE:
            reload_libraries()
            if not LIBRARIES:
                return jsonify({"started": False, "message": "請先在聲淵加入音效庫"})
        _UPDATE_STOP = False
        _write_update_status("scanning", "正在準備…")
        _STATE["state"] = "updating"
        _STATE["message"] = "正在準備釋放顯存並執行增量更新…"
        _STATE["error"] = ""
        threading.Thread(target=_run_update_background, args=(extra_args,), daemon=True).start()
        return jsonify({"started": True, "message": "已開始增量更新索引"})


@app.get("/api/update/status")
def api_update_status():
    upd_file = HERE / _ACTIVE_INDEX_DIR / "_update_status.json"
    if upd_file.exists():
        try:
            return jsonify(json.loads(upd_file.read_text(encoding="utf-8")))
        except Exception:
            pass
    return jsonify({"state": _STATE["state"], "message": _STATE["message"]})


def _pairwise_dup_scan(
    q_np: np.ndarray,
    c_np: np.ndarray,
    q_paths: list[str],
    c_paths: list[str],
    same_set: bool,
    threshold: float,
    dev: torch.device,
    calc_dtype: torch.dtype,
    block_q: int = 512,
    block_c: int = 65536,
) -> list[tuple[str, str, float]]:
    """雙層分塊相似度掃描，限制單次顯存占用，並跳過同集合的下三角區塊。"""
    pairs: list[tuple[str, str, float]] = []
    n_c = len(c_paths)
    n_q = len(q_paths)
    with torch.no_grad():
        for cs in range(0, n_c, block_c):
            ce = min(n_c, cs + block_c)
            c_t = torch.from_numpy(c_np[cs:ce]).to(device=dev, dtype=calc_dtype)
            c_cols = torch.arange(cs, ce, device=dev).unsqueeze(0) if same_set else None
            for s in range(0, n_q, block_q):
                if same_set and ce <= s:
                    continue
                e_idx = min(n_q, s + block_q)
                q_t = torch.from_numpy(q_np[s:e_idx]).to(device=dev, dtype=calc_dtype)
                sim_mat = torch.mm(q_t, c_t.t())
                if same_set and cs <= e_idx - 1:
                    rows_abs = torch.arange(s, e_idx, device=dev).unsqueeze(1)
                    sim_mat.masked_fill_(c_cols <= rows_abs, -2.0)

                hits = torch.nonzero(sim_mat >= threshold, as_tuple=False)
                if hits.numel() == 0:
                    continue
                vals = sim_mat[hits[:, 0], hits[:, 1]].float().cpu().numpy()
                hits_cpu = hits.cpu().numpy()
                for (ri, ci), sc in zip(hits_cpu, vals):
                    bp_q = q_paths[s + int(ri)]
                    bp_c = c_paths[cs + int(ci)]
                    if bp_q == bp_c:
                        continue
                    pairs.append((bp_q, bp_c, float(sc)))
            del c_t
    return pairs


def _compute_dasheng_duplicates(
    scope_prefix: str = "",
    cross_library: bool = False,
    threshold: float = 0.97,
    max_groups: int = 200,
    max_scan: int = 15000,
) -> dict:
    """唯讀 dasheng 向量，以分塊餘弦相似度偵測聲學近似重複（自動排除同檔 #t= 變體互比）。"""
    t0 = time.perf_counter()
    scope_raw = (scope_prefix or "").strip()
    rel_prefix = ""
    if scope_raw:
        norm_scope = os.path.normpath(scope_raw).rstrip("\\/")
        root_prefix = next((p for p, r in LIBRARIES if r.rstrip("\\/").lower() == norm_scope.lower()), None)
        if root_prefix is not None:
            rel_prefix = root_prefix.rstrip("\\")
        else:
            rel = _to_rel_path(scope_raw)
            if rel is None:
                return {
                    "groups": [],
                    "scanned": 0,
                    "total_in_scope": 0,
                    "truncated": False,
                    "elapsed_ms": int((time.perf_counter() - t0) * 1000),
                    "error": "此資料夾不在 AI 索引的音效庫路徑範圍內",
                }
            rel_prefix = rel.replace("/", "\\").rstrip("\\")

    with _ENGINE_LOCK:
        if _STATE["state"] != "ready" or "dasheng" not in ENGINES:
            return {
                "groups": [],
                "scanned": 0,
                "total_in_scope": 0,
                "truncated": False,
                "elapsed_ms": int((time.perf_counter() - t0) * 1000),
                "error": "AI 引擎或 dasheng 模型尚未就緒",
            }
        e = ENGINES["dasheng"]
        emb = e["emb"]
        is_unit = bool(e.get("emb_is_unit", True))
        b2i = e["base_to_indices"]

        all_paths = list(b2i.keys())
        all_idxs = np.array([b2i[bp][0] for bp in all_paths], dtype=np.int64)

        if rel_prefix:
            pref_l = rel_prefix.lower() + "\\"
            q_pos = [
                i for i, bp in enumerate(all_paths)
                if bp.replace("/", "\\").lower() == rel_prefix.lower()
                or bp.replace("/", "\\").lower().startswith(pref_l)
            ]
        else:
            q_pos = list(range(len(all_paths)))

        total_in_scope = len(q_pos)
        if total_in_scope == 0:
            return {
                "groups": [],
                "scanned": 0,
                "total_in_scope": 0,
                "truncated": False,
                "elapsed_ms": int((time.perf_counter() - t0) * 1000),
            }

        truncated = False
        if len(q_pos) > max_scan:
            q_pos = q_pos[:max_scan]
            truncated = True

        same_set = (not rel_prefix) or (not cross_library)
        q_paths = [all_paths[i] for i in q_pos]
        q_row_idxs = all_idxs[q_pos]

        if same_set:
            c_paths = q_paths
            c_row_idxs = q_row_idxs
        else:
            c_paths = all_paths
            c_row_idxs = all_idxs

        q_np = np.array(emb[q_row_idxs], dtype=np.float32, copy=True)
        c_np = q_np if same_set else np.array(emb[c_row_idxs], dtype=np.float32, copy=True)

    # 鎖外進行分塊相似度計算，不阻塞同時進行的搜尋請求
    if not is_unit:
        qn = np.linalg.norm(q_np, axis=1, keepdims=True)
        q_np /= np.maximum(qn, 1e-12)
        if not same_set:
            cn = np.linalg.norm(c_np, axis=1, keepdims=True)
            c_np /= np.maximum(cn, 1e-12)

    use_cuda = torch.cuda.is_available() and len(c_paths) >= 256
    if use_cuda:
        try:
            with _MODEL_LOCK:
                pairs = _pairwise_dup_scan(
                    q_np, c_np, q_paths, c_paths, same_set, threshold,
                    torch.device("cuda"), torch.float16,
                )
        except RuntimeError as ex:
            if "out of memory" in str(ex).lower() or isinstance(ex, getattr(torch.cuda, "OutOfMemoryError", ())):
                try:
                    torch.cuda.empty_cache()
                except Exception:
                    pass
                pairs = _pairwise_dup_scan(
                    q_np, c_np, q_paths, c_paths, same_set, threshold,
                    torch.device("cpu"), torch.float32,
                )
            else:
                raise
    else:
        pairs = _pairwise_dup_scan(
            q_np, c_np, q_paths, c_paths, same_set, threshold,
            torch.device("cpu"), torch.float32,
        )

    # Union-Find 聚群（單組上限 20 筆防止低門檻爆炸成超大群組）
    pairs.sort(key=lambda x: x[2], reverse=True)
    parent: dict[str, str] = {}
    size_map: dict[str, int] = {}
    max_sim_map: dict[str, float] = {}

    def find(x: str) -> str:
        parent.setdefault(x, x)
        size_map.setdefault(x, 1)
        while parent[x] != x:
            parent[x] = parent[parent[x]]
            x = parent[x]
        return x

    for u, v, sc in pairs:
        ru, rv = find(u), find(v)
        if ru == rv:
            if sc > max_sim_map.get(ru, 0.0):
                max_sim_map[ru] = sc
            continue
        su, sv = size_map[ru], size_map[rv]
        if su + sv > 20:
            continue
        if su < sv:
            ru, rv = rv, ru
        parent[rv] = ru
        size_map[ru] = su + sv
        max_sim_map[ru] = max(sc, max_sim_map.get(ru, 0.0), max_sim_map.get(rv, 0.0))

    groups_dict: dict[str, list[str]] = {}
    for p in list(parent.keys()):
        r = find(p)
        groups_dict.setdefault(r, []).append(p)

    groups_out = []
    for root, members in groups_dict.items():
        members = sorted(m for m in members if _to_full_path(m))     # 已移出聲淵的庫不列入
        if len(members) < 2:
            continue
        groups_out.append({
            "similarity": round(min(1.0, max_sim_map.get(root, threshold)), 4),
            "paths": [_to_full_path(m) for m in members],
        })

    groups_out.sort(key=lambda g: (g["similarity"], len(g["paths"])), reverse=True)
    groups_out = groups_out[:max_groups]

    return {
        "groups": groups_out,
        "scanned": len(q_paths),
        "total_in_scope": total_in_scope,
        "truncated": truncated,
        "elapsed_ms": int((time.perf_counter() - t0) * 1000),
    }


@app.post("/api/duplicates")
def api_duplicates():
    if _STATE["state"] != "ready":
        return jsonify({"error": _STATE["message"], "groups": []}), 503

    data = request.get_json(silent=True) or {}
    scope_prefix = str(data.get("scope_prefix", "") or "").strip()
    cross_library = bool(data.get("cross_library", False))
    threshold = _safe_float(data.get("threshold", 0.97), 0.97)
    if threshold is None:
        threshold = 0.97
    threshold = max(0.85, min(0.999, threshold))
    max_groups = _safe_int(data.get("max_groups", 200), 200, 1, 500)
    max_scan = _safe_int(data.get("max_scan", 15000), 15000, 100, 60000)

    res = _compute_dasheng_duplicates(
        scope_prefix=scope_prefix,
        cross_library=cross_library,
        threshold=threshold,
        max_groups=max_groups,
        max_scan=max_scan,
    )
    status = 422 if res.get("error") and not res.get("groups") else 200
    return jsonify(res), status


@app.post("/api/shutdown")
def api_shutdown():
    def _bye():
        time.sleep(0.08)
        try:
            if _UPDATE_PROC is not None and _UPDATE_PROC.poll() is None:
                _UPDATE_PROC.terminate()
            _unload_engines()
        finally:
            os._exit(0)

    threading.Thread(target=_bye, daemon=True).start()
    return jsonify({"ok": True})


def main():
    global _ACTIVE_INDEX_DIR
    ap = argparse.ArgumentParser()
    ap.add_argument("--index", default=INDEX_DIR)
    ap.add_argument("--port", type=int, default=PORT)
    args = ap.parse_args()
    _ACTIVE_INDEX_DIR = args.index

    threading.Thread(target=_load_engines_sync, args=(_ACTIVE_INDEX_DIR,), daemon=True).start()

    import logging
    logging.getLogger("werkzeug").setLevel(logging.ERROR)
    app.run(host="127.0.0.1", port=args.port, threaded=True, use_reloader=False)


if __name__ == "__main__":
    main()
