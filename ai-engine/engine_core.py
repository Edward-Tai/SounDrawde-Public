"""聲淵內建 AI 檢索核心庫：
1. 音檔單次讀取與多取樣率同步變體切片（方案 B Sub-clip Indexing：32 kHz 供 CLAP2-Large，16 kHz 供 GLAP/Dasheng）
2. 選區音訊即時抽取（供波形框選找相似）
3. 三大引擎封裝：
   - CLAP2-Large (`hf-hub:laion/clap2-large-audioxl-s1B`, 32kHz, 960維)
   - GLAP (`mispeech/GLAP`, 16kHz, 1024維，內建 Meta SONAR 多語言文字編碼)
   - Dasheng (`16kHz`, 768維純聲學頻譜/包絡骨幹，與 GLAP 單次前向同步提取)
4. 遊戲音效詞庫擴充、繁轉簡、平行翻譯與人聲正則
"""
import json
import os
import pathlib
import re
import shutil
import subprocess
import threading
import time
import urllib.parse
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import numpy as np
import soundfile as sf
import soxr
import torch

HERE = Path(__file__).parent
CONFIG_PATH = HERE / "config.json"

INDEX_DIR = "index_full"
CLAP2_MODEL = "hf-hub:laion/clap2-large-audioxl-s1B"
PORT = 17860

# 引擎資料夾自己有 config.json（開發機）就照它執行；沒有才用聲淵產生的設定（SV_AI_CONFIG）。
APP_CONFIG = os.environ.get("SV_AI_CONFIG", "").strip()
APP_MODE = not CONFIG_PATH.exists() and bool(APP_CONFIG)
_ACTIVE_CONFIG = Path(APP_CONFIG) if APP_MODE else CONFIG_PATH
# 聲淵安裝的 AI 把 GLAP（safetensors 版）與 SONAR 斷詞檔放在自己的模型資料夾；沒設定時用套件預設的下載位置。
GLAP_DIR = os.environ.get("SV_GLAP_DIR", "").strip()
GLAP_FILES = ("model.safetensors", "sentencepiece.source.256000.model")

# 音效庫清單 [(索引路徑前綴, 根目錄)]。
# 單庫設定（lib_root）前綴為空字串，索引路徑就是相對路徑；聲淵管理的多庫則是「@庫名\\相對路徑」，
# 磁碟機代號或位置改變時只要庫名相同，索引就能沿用。
LIBRARIES: list[tuple[str, str]] = []


def reload_libraries() -> None:
    """重讀設定檔裡的音效庫（聲淵增減音效庫後不必重啟引擎）。"""
    cfg = json.loads(_ACTIVE_CONFIG.read_text(encoding="utf-8-sig")) if _ACTIVE_CONFIG.exists() else {}
    libs: list[tuple[str, str]] = []
    if cfg.get("lib_root"):
        libs.append(("", os.path.normpath(cfg["lib_root"])))
    elif APP_MODE:
        for lib in cfg.get("libraries") or []:
            libs.append((f"@{lib['key']}\\", os.path.normpath(lib["path"])))
    LIBRARIES[:] = libs


def prefix_of(rel_path: str) -> str | None:
    """索引路徑屬於哪個音效庫（回傳前綴）；已從聲淵移除的庫回傳 None。"""
    for prefix, _ in LIBRARIES:
        if rel_path.startswith(prefix):
            return prefix
    return None


def strip_prefix(rel_path: str) -> str:
    """去掉「@庫名\\」：關鍵字與人聲判斷只看庫內路徑，庫名不影響搜尋結果。"""
    if APP_MODE and rel_path.startswith("@"):
        return rel_path.partition("\\")[2]
    return rel_path


def to_full_path(rel_path: str) -> str:
    for prefix, root in LIBRARIES:
        if rel_path.startswith(prefix):
            return os.path.normpath(os.path.join(root, rel_path[len(prefix):]))
    return ""


def to_rel_path(path: str) -> str | None:
    """完整路徑 → 索引路徑；音效庫互相包含時取最內層。不在任何音效庫內回傳 None。"""
    norm_p = os.path.normpath(path)
    low = norm_p.lower()
    best: tuple[int, str] | None = None
    for prefix, root in LIBRARIES:
        base = root.rstrip("\\/") + os.sep
        if low.startswith(base.lower()) and (best is None or len(base) > best[0]):
            best = (len(base), prefix)
    if best is not None:
        return best[1] + norm_p[best[0]:]
    return None if os.path.isabs(path) else norm_p


def missing_models() -> list[str]:
    """聲淵管理模式下檢查模型檔是否已下載，避免載入時無預警下載數 GB。"""
    missing = []
    try:
        from huggingface_hub.constants import HF_HUB_CACHE
        snap = Path(HF_HUB_CACHE) / ("models--" + CLAP2_MODEL.removeprefix("hf-hub:").replace("/", "--")) / "snapshots"
        if not any(snap.glob("*/*.safetensors")):
            missing.append("CLAP2-Large")
    except Exception:
        missing.append("CLAP2-Large")
    glap = [Path(GLAP_DIR) / n for n in GLAP_FILES] if GLAP_DIR else [Path(torch.hub.get_dir()) / "checkpoints" / "glap_checkpoint.pt"]
    if not all(p.exists() for p in glap):
        missing.append("GLAP")
    return missing


if _ACTIVE_CONFIG.exists():
    _cfg = json.loads(_ACTIVE_CONFIG.read_text(encoding="utf-8-sig"))
    if _cfg.get("index_dir"):
        INDEX_DIR = str(_cfg["index_dir"])
    if _cfg.get("clap2_model"):
        CLAP2_MODEL = str(_cfg["clap2_model"])
    if _cfg.get("port"):
        PORT = int(_cfg["port"])
    reload_libraries()

AUDIO_EXTS = {".wav", ".mp3", ".ogg", ".aif", ".aiff", ".flac", ".wma", ".m4a", ".opus"}
ALL_MODELS = ("clap2", "glap", "dasheng")

# 方案 B 切片參數（與既有的 index_full/glap 與 dasheng 100% 一致）
SCAN_SECONDS = 90.0
MAX_SECONDS = 5.0
MIN_ACTIVE_SECONDS = 1.5
MIN_AUDIO_SECONDS = 0.01     # 短於此長度不分析；按鈕音、鼓點常只有 20~50 毫秒，不可設太高
SILENT_PEAK = 1e-4           # 峰值低於此值（-80 dB）視為無聲
MAX_CLIPS_PER_FILE = 10
SILENCE_GAP_SEC = 0.28

VO_REGEX = re.compile(
    r"(?:(?<![a-z])vo(?![a-z])|(?<![a-z])npc(?![a-z])|voice|speech|vocal|dialogue|dialog|人聲|人声|台詞|台词|語音|语音|配音)",
    re.IGNORECASE,
)

FFMPEG = shutil.which("ffmpeg") or shutil.which(
    "ffmpeg", path=os.path.expandvars(r"%LOCALAPPDATA%\Microsoft\WinGet\Links")
)

_GPU_LIMIT_APPLIED = False


def limit_gpu_memory(fraction: float = 0.86):
    """對 6 GB 等級顯卡設定 PyTorch 顯存上限，防止 Windows 溢出至系統共用記憶體導致嚴重掉速。"""
    global _GPU_LIMIT_APPLIED
    if _GPU_LIMIT_APPLIED or not torch.cuda.is_available():
        return
    try:
        torch.cuda.set_per_process_memory_fraction(fraction, 0)
        _GPU_LIMIT_APPLIED = True
    except Exception:
        pass


def l2_normalize(x: np.ndarray, inplace: bool = False) -> np.ndarray:
    """L2 單位向量化。"""
    if inplace and isinstance(x, np.ndarray) and x.dtype == np.float32:
        norms = np.linalg.norm(x, axis=-1, keepdims=True)
        np.maximum(norms, 1e-12, out=norms)
        x /= norms
        return x
    x = np.asarray(x, dtype=np.float32)
    norms = np.linalg.norm(x, axis=-1, keepdims=True)
    norms = np.maximum(norms, 1e-12)
    return (x / norms).astype(np.float32)


def l2_norm_tensor(x: torch.Tensor) -> torch.Tensor:
    return torch.nn.functional.normalize(x.float(), dim=-1)


def parse_clip_id(clip_id: str) -> tuple[str, float | None, float | None]:
    """解析索引路徑與 #t=start,end 時間標記。"""
    if "#t=" in clip_id:
        base, t_part = clip_id.rsplit("#t=", 1)
        try:
            s_str, e_str = t_part.split(",", 1)
            return base, float(s_str), float(e_str)
        except Exception:
            return base, None, None
    return clip_id, None, None


def audio_ext(path: str) -> str:
    """副檔名（小寫）。檔名只有「.wav」時 os.path.splitext 會當成沒有副檔名，這裡與聲淵的判斷一致。"""
    name = os.path.basename(path)
    dot = name.rfind(".")
    return name[dot:].lower() if dot >= 0 else ""


def _to_mono(data: np.ndarray) -> np.ndarray:
    """混成單聲道（輸入為 [取樣, 聲道]）。左右反相會互相抵銷：平均後幾乎無聲時，改取較大聲的聲道。"""
    mono = data.mean(axis=1)
    if data.shape[1] < 2 or len(data) == 0 or float(np.abs(mono).max()) >= SILENT_PEAK:
        return mono
    loudest = int(np.argmax(np.square(data, dtype=np.float64).sum(axis=0)))
    return data[:, loudest].copy()


def _ffmpeg_decode(path: str, sr: int, scan_sec: float, channels: int) -> np.ndarray:
    out = subprocess.run(
        [FFMPEG, "-v", "quiet", "-t", str(scan_sec), "-i", path,
         "-f", "f32le", "-ac", str(channels), "-ar", str(sr), "-"],
        capture_output=True,
        timeout=60,
    ).stdout
    data = np.frombuffer(out, dtype=np.float32)
    return data[: data.size // channels * channels].reshape(-1, channels)


def _read_raw_audio(path: str, sr: int, scan_sec: float) -> np.ndarray | None:
    """優先用 soundfile 讀取，失敗再用 ffmpeg。"""
    try:
        info = sf.info(path)
        frames = int(min(info.frames, scan_sec * info.samplerate))
        if frames <= 0:
            return None
        data, file_sr = sf.read(path, frames=frames, dtype="float32", always_2d=True)
        data = _to_mono(data)
        if file_sr != sr:
            data = soxr.resample(data, file_sr, sr).astype(np.float32)
        return data
    except Exception:
        pass
    if not FFMPEG:
        return None
    try:
        data = _ffmpeg_decode(path, sr, scan_sec, 1)[:, 0]
        if data.size and float(np.abs(data).max()) < SILENT_PEAK:
            # 可能是反相抵銷：保留左右聲道重讀一次再判斷
            data = _to_mono(_ffmpeg_decode(path, sr, scan_sec, 2))
        return data if data.size else None
    except Exception:
        return None


def _find_best_window_offset(x: np.ndarray, sr: int, target_len: int) -> int:
    frame_len = max(1, int(sr * 0.1))
    n_frames = len(x) // frame_len
    if n_frames < 2:
        return 0
    trimmed = x[: n_frames * frame_len].reshape(n_frames, frame_len)
    rms = np.sqrt(np.mean(trimmed ** 2, axis=1))
    onset = np.maximum(0.0, np.diff(rms, prepend=rms[0]))
    score_per_frame = rms + 2.0 * onset
    win_frames = max(1, target_len // frame_len)
    if win_frames >= n_frames:
        return 0
    cumsum = np.concatenate([[0.0], np.cumsum(score_per_frame)])
    win_scores = cumsum[win_frames:] - cumsum[:-win_frames]
    best_frame = int(np.argmax(win_scores))
    return min(best_frame * frame_len, len(x) - target_len)


def _segment_and_crop_clips(
    x: np.ndarray,
    sr: int,
    max_sec: float,
    max_clips: int,
) -> list[dict]:
    total_samples = len(x)
    if total_samples < int(sr * MIN_AUDIO_SECONDS):
        return []
    global_peak = float(np.abs(x).max())
    if global_peak < SILENT_PEAK:
        return []

    total_dur = total_samples / sr
    hop = max(1, int(sr * 0.02))
    n_frames = total_samples // hop
    if n_frames < 3:
        w = (x / global_peak * 0.9).astype(np.float32)
        return [{"wav": w, "start": 0.0, "end": round(total_dur, 2), "is_subclip": False}]

    frames = x[: n_frames * hop].reshape(n_frames, hop)
    frame_peaks = np.abs(frames).max(axis=1)
    thresh = max(global_peak * 0.015, 1e-4)
    active = frame_peaks >= thresh
    if not np.any(active):
        return []

    padded = np.concatenate([[False], active, [False]])
    diff = np.diff(padded.astype(np.int8))
    starts = np.flatnonzero(diff == 1)
    ends = np.flatnonzero(diff == -1)

    min_gap_frames = max(1, int(round(SILENCE_GAP_SEC / 0.02)))
    merged_regions = []
    cur_s, cur_e = int(starts[0]), int(ends[0])
    for s, e in zip(starts[1:], ends[1:]):
        if int(s) - cur_e < min_gap_frames:
            cur_e = int(e)
        else:
            merged_regions.append((cur_s, cur_e))
            cur_s, cur_e = int(s), int(e)
    merged_regions.append((cur_s, cur_e))

    pad_samples = int(sr * 0.04)
    min_clip_samples = int(sr * 0.06)
    target_len = int(sr * max_sec)
    candidate_clips = []

    for sf_idx, ef_idx in merged_regions:
        s_smp = max(0, sf_idx * hop - pad_samples)
        e_smp = min(total_samples, ef_idx * hop + pad_samples)
        if e_smp - s_smp < min_clip_samples:
            continue
        seg = x[s_smp:e_smp]
        seg_peak = float(np.abs(seg).max())
        if seg_peak < global_peak * 0.08 or seg_peak < 1e-4:
            continue

        if len(seg) > target_len:
            rel_offset = _find_best_window_offset(seg, sr, target_len)
            s_smp = s_smp + rel_offset
            e_smp = s_smp + target_len
            seg = x[s_smp:e_smp]
            seg_peak = float(np.abs(seg).max())
            if seg_peak < 1e-4:
                continue

        norm_seg = (seg / seg_peak * 0.9).astype(np.float32)
        rms_val = float(np.sqrt(np.mean(seg ** 2)))
        strength = seg_peak + 2.0 * rms_val
        candidate_clips.append({
            "wav": norm_seg,
            "start": round(s_smp / sr, 2),
            "end": round(e_smp / sr, 2),
            "strength": strength,
        })

    if not candidate_clips:
        if total_samples > target_len:
            off = _find_best_window_offset(x, sr, target_len)
            seg = x[off : off + target_len]
            pk = float(np.abs(seg).max())
            if pk < 1e-4:
                return []
            return [{
                "wav": (seg / pk * 0.9).astype(np.float32),
                "start": round(off / sr, 2),
                "end": round((off + target_len) / sr, 2),
                "is_subclip": True,
            }]
        return [{
            "wav": (x / global_peak * 0.9).astype(np.float32),
            "start": 0.0,
            "end": round(total_dur, 2),
            "is_subclip": False,
        }]

    if len(candidate_clips) > max_clips:
        candidate_clips.sort(key=lambda c: -c["strength"])
        candidate_clips = candidate_clips[:max_clips]
        candidate_clips.sort(key=lambda c: c["start"])

    is_multi = len(candidate_clips) > 1
    results = []
    for c in candidate_clips:
        clip_dur = c["end"] - c["start"]
        is_sub = is_multi or (total_dur > max_sec + 1.0 and clip_dur < total_dur * 0.8)
        results.append({
            "wav": c["wav"],
            "start": c["start"],
            "end": c["end"],
            "is_subclip": is_sub,
        })
    return results


def load_audio_clips_multi_sr(
    path: str,
    srs: tuple[int, ...] = (48000, 32000, 16000),
    max_sec: float = MAX_SECONDS,
    max_clips: int = MAX_CLIPS_PER_FILE,
    start_offset: float = 0.0,
    end_offset: float | None = None,
) -> list[dict]:
    """單次從硬碟讀檔，先以 48 kHz 執行方案 B 切點偵測，再同步重取樣至目標取樣率。"""
    base_sr = max(srs)
    scan_sec = max(SCAN_SECONDS, max_sec)
    if end_offset is not None and end_offset > start_offset:
        scan_sec = end_offset
    raw = _read_raw_audio(path, base_sr, scan_sec)
    if raw is None:
        return []

    if start_offset > 0 or (end_offset is not None and end_offset > start_offset):
        s_idx = max(0, int(start_offset * base_sr))
        e_idx = int(end_offset * base_sr) if end_offset else len(raw)
        raw = raw[s_idx:e_idx]
        if raw.size < int(base_sr * MIN_AUDIO_SECONDS):
            return []

    base_clips = _segment_and_crop_clips(raw, base_sr, max_sec, max_clips)
    if not base_clips:
        return []

    results = []
    for c in base_clips:
        w_base = c["wav"]
        wav_dict = {}
        if base_sr in srs:
            wav_dict[base_sr] = w_base
        for target_sr in srs:
            if target_sr != base_sr:
                w_res = soxr.resample(w_base, base_sr, target_sr).astype(np.float32)
                pk = float(np.abs(w_res).max())
                if pk > 1e-4:
                    w_res = (w_res / pk * 0.9).astype(np.float32)
                wav_dict[target_sr] = w_res
        results.append({
            "wavs": wav_dict,
            "start": round(c["start"] + start_offset, 2),
            "end": round(c["end"] + start_offset, 2),
            "is_subclip": c["is_subclip"] or (start_offset > 0),
        })
    return results


def explain_no_clips(path: str) -> str:
    """說明音檔為何抽不出片段，供錯誤紀錄使用（只在失敗時呼叫，會重讀一次檔案）。"""
    sr = 48000
    raw = _read_raw_audio(path, sr, SCAN_SECONDS)
    if raw is None or raw.size == 0:
        return "無法解碼"
    if raw.size < int(sr * MIN_AUDIO_SECONDS):
        return f"太短（{raw.size / sr * 1000:.0f} 毫秒）"
    return "無聲"


def load_audio_region_multi_sr(
    path: str,
    start_sec: float | None = None,
    end_sec: float | None = None,
    srs: tuple[int, ...] = (32000, 16000),
) -> dict[int, np.ndarray] | None:
    """從音檔指定秒數區間直接抽取各模型取樣率波形（用於指定區間或選區找相似）。"""
    base_sr = max(srs)
    scan_sec = min(end_sec + 0.1, 180.0) if (end_sec is not None and end_sec > 0) else 30.0
    raw = _read_raw_audio(path, base_sr, scan_sec)
    if raw is None or raw.size < int(base_sr * MIN_AUDIO_SECONDS):
        return None
    s_i = max(0, int((start_sec or 0.0) * base_sr))
    e_i = min(len(raw), int(end_sec * base_sr)) if (end_sec is not None and end_sec > 0) else len(raw)
    seg = raw[s_i:e_i]
    if seg.size < int(base_sr * MIN_AUDIO_SECONDS):
        return None
    max_len = int(base_sr * 25.0)
    if len(seg) > max_len:
        off = _find_best_window_offset(seg, base_sr, max_len)
        seg = seg[off : off + max_len]
    pk = float(np.abs(seg).max())
    if pk < 1e-4:
        return None
    seg = (seg / pk * 0.9).astype(np.float32)

    out = {}
    for target_sr in srs:
        w = seg if target_sr == base_sr else soxr.resample(seg, base_sr, target_sr).astype(np.float32)
        wpk = float(np.abs(w).max())
        if wpk > 1e-4:
            w = (w / wpk * 0.9).astype(np.float32)
        out[target_sr] = w
    return out


def prepare_for_embedding(w: np.ndarray, sr: int) -> np.ndarray:
    """極短瞬態音效（< 1.5 秒）重複拼接，避免被補零靜音稀釋。"""
    min_len = int(sr * MIN_ACTIVE_SECONDS)
    if len(w) >= min_len:
        return w
    gap = np.zeros(int(sr * 0.08), dtype=np.float32)
    unit = np.concatenate([w, gap])
    reps = (min_len + len(unit) - 1) // len(unit)
    return np.tile(unit, reps)[:min_len]


# ============================================================================
# 繁體 / 簡體 / 英文 遊戲音效詞彙擴充與平行翻譯
# ============================================================================

_TRAD_TO_SIMP = str.maketrans(
    "揮劍刀斬擊砍刺盾護防禦科幻激光電電磁砲炮槍彈爆破炸裂碎火焰燒水波浪風暴"
    "雨雪冰凍石頭鐵鋼金銀銅木門關開鎖鏈條鐘鈴聲響音機械機器人怪獸龍吼叫咆哮嘶"
    "步跑跳躍落地面泥土草叢森林洞穴鬼魂魔術法陣治療補血升級勝利失敗獎勵硬幣錢"
    "寶箱閃光蓄力充能釋放衝撞碰撞摩擦滑動旋轉飛翔翅膀箭弓拳腳踢打鬥戰鬥環境場"
    "景背景車船飛機螺旋槳警報蜂鳴按鈕鍵盤提示錯誤確認取消氣泡液體黏稠"
    "骨頭肉血撕裂切割玻璃鏡子陶瓷紙張書翻頁布料衣服皮革呼吸喘氣心跳笑哭喊叫語"
    "言台詞聽見聞長短高低強弱重輕快慢大中小遠近內外深淺厚薄亮暗清脆沉悶渾厚尖"
    "銳刺耳迴音殘響立體環繞連續間斷隨機變化層次質感顆粒電流脈衝護罩力場傳送門",
    "挥剑刀斩击砍刺盾护防御科幻激光电电磁炮炮枪弹爆破炸裂碎火焰烧水波浪风暴"
    "雨雪冰冻石头铁钢金银铜木门关开锁链条钟铃声响音机械机器人怪兽龙吼叫咆哮嘶"
    "步跑跳跃落地面泥土草丛森林洞穴鬼魂魔术法阵治疗补血升级胜利失败奖励硬币钱"
    "宝箱闪光蓄力充能释放冲撞碰撞摩擦滑动旋转飞翔翅膀箭弓拳脚踢打斗战斗环境场"
    "景背景车船飞机螺旋桨警报蜂鸣按钮键盘提示错误确认取消气泡液体粘稠"
    "骨头肉血撕裂切割玻璃镜子陶瓷纸张书翻页布料衣服皮革呼吸喘气心跳笑哭喊叫语"
    "言台词听见闻长短高低强弱重轻快慢大中小远近内外深浅厚薄亮暗清脆沉闷浑厚尖"
    "锐刺耳回音残响立体环绕连续间断随机变化层次质感颗粒电流脉冲护罩力场传送门",
)

SFX_LEXICON = [
    ("揮劍", "挥剑", ["sword swing", "sword whoosh", "sword slash", "blade swing", "sword", "swing", "slash", "whoosh", "swish", "blade"]),
    ("劍", "剑", ["sword", "blade", "slash", "katana", "dagger", "rapier"]),
    ("刀", "刀", ["blade", "knife", "slash", "katana", "sword", "cut"]),
    ("揮砍", "挥砍", ["swing", "slash", "whoosh", "swish", "hack", "chop"]),
    ("揮", "挥", ["swing", "whoosh", "swish", "whip"]),
    ("斬", "斩", ["slash", "slice", "cut", "cleave", "sword"]),
    ("刺", "刺", ["stab", "pierce", "thrust", "puncture"]),
    ("科幻護盾", "科幻护盾", ["sci-fi shield", "energy shield", "force field", "futuristic barrier", "scifi", "sci-fi", "shield", "forcefield", "barrier", "deflect"]),
    ("科幻", "科幻", ["sci-fi", "scifi", "futuristic", "cyber", "synth", "space", "alien", "tech"]),
    ("護盾", "护盾", ["shield", "forcefield", "force field", "barrier", "defense", "deflect", "guard", "armor"]),
    ("防護罩", "防护罩", ["force field", "forcefield", "energy shield", "barrier", "shield"]),
    ("盾", "盾", ["shield", "block", "parry", "guard", "barrier"]),
    ("能量", "能量", ["energy", "power", "plasma", "charge", "pulse", "surge", "aura"]),
    ("充能", "充能", ["charge up", "power up", "charging", "riser", "buildup", "build up"]),
    ("蓄力", "蓄力", ["charge up", "charging", "power up", "buildup", "riser"]),
    ("雷射", "激光", ["laser", "beam", "blaster", "ray", "zap", "plasma", "pew"]),
    ("激光", "激光", ["laser", "beam", "blaster", "ray", "zap"]),
    ("魔法", "魔法", ["magic", "spell", "arcane", "wizard", "enchant", "cast", "mystic", "sorcery"]),
    ("法術", "法术", ["spell", "magic", "cast", "enchant", "hex"]),
    ("技能", "技能", ["skill", "ability", "spell", "special", "cast", "attack"]),
    ("治療", "治疗", ["heal", "healing", "restore", "buff", "cure", "regen"]),
    ("爆炸", "爆炸", ["explosion", "explode", "blast", "boom", "detonation", "bomb", "burst"]),
    ("手榴彈", "手榴弹", ["grenade", "explosion", "blast", "bomb"]),
    ("槍", "枪", ["gun", "gunshot", "rifle", "pistol", "shoot", "shot", "firearm", "bullet"]),
    ("射擊", "射击", ["shoot", "shot", "gunshot", "fire", "blaster"]),
    ("衝擊", "冲击", ["impact", "hit", "crash", "slam", "smash", "thud", "punch"]),
    ("重擊", "重击", ["heavy hit", "heavy impact", "smash", "slam", "crush", "punch", "thud"]),
    ("打擊", "打击", ["hit", "impact", "strike", "punch", "kick", "blow", "slap"]),
    ("碰撞", "碰撞", ["collision", "crash", "impact", "clank", "clatter", "bump"]),
    ("金屬", "金属", ["metal", "metallic", "iron", "steel", "clang", "clank", "scrape", "anvil"]),
    ("鐵門", "铁门", ["metal door", "iron door", "gate", "prison door", "heavy door"]),
    ("門", "门", ["door", "gate", "hatch", "slam", "creak", "open", "close"]),
    ("開門", "开门", ["door open", "opening door", "creak"]),
    ("關門", "关门", ["door close", "door slam", "closing door"]),
    ("機械", "机械", ["mechanical", "mech", "mechanism", "gear", "servo", "robot", "machine", "hydraulic"]),
    ("機器人", "机器人", ["robot", "mech", "cyborg", "servo", "android", "droid"]),
    ("怪物", "怪物", ["monster", "creature", "beast", "demon", "zombie", "growl", "roar", "snarl"]),
    ("咆哮", "咆哮", ["roar", "growl", "howl", "bellow", "monster", "snarl"]),
    ("吼", "吼", ["roar", "growl", "howl", "scream", "shriek"]),
    ("腳步", "脚步", ["footstep", "footsteps", "step", "walk", "run", "stomp"]),
    ("水", "水", ["water", "splash", "liquid", "aqua", "bubble", "drip", "pour", "swim"]),
    ("水花", "水花", ["water splash", "splash", "splatter", "water"]),
    ("黏稠", "粘稠", ["slime", "squish", "goo", "ooze", "wet", "mud", "flesh", "gore"]),
    ("史萊姆", "史莱姆", ["slime", "goo", "squish", "jelly", "blob"]),
    ("火", "火", ["fire", "flame", "burn", "blaze", "inferno", "torch", "whoosh", "ignite"]),
    ("火焰", "火焰", ["fire", "flame", "burning", "blaze", "torch"]),
    ("雷", "雷", ["thunder", "lightning", "electric", "zap", "bolt", "spark", "shock"]),
    ("閃電", "闪电", ["lightning", "thunder", "electric", "bolt", "zap", "spark"]),
    ("電", "电", ["electric", "electricity", "spark", "zap", "buzz", "shock", "voltage"]),
    ("風", "风", ["wind", "whoosh", "breeze", "gust", "gale", "howl", "air"]),
    ("冰", "冰", ["ice", "freeze", "frost", "shatter", "crystal", "glacier", "cold"]),
    ("碎冰", "碎冰", ["ice shatter", "ice crack", "freeze", "ice"]),
    ("玻璃", "玻璃", ["glass", "shatter", "smash", "break", "window"]),
    ("石頭", "石头", ["rock", "stone", "boulder", "debris", "rubble", "earth", "crumble"]),
    ("木頭", "木头", ["wood", "wooden", "plank", "creak", "break", "splinter"]),
    ("硬幣", "硬币", ["coin", "coins", "gold", "money", "jingle", "chime", "cash", "treasure"]),
    ("寶箱", "宝箱", ["chest", "treasure", "loot", "box", "unlock"]),
    ("按鈕", "按钮", ["button", "click", "switch", "ui", "interface", "press", "beep", "tap"]),
    ("介面", "界面", ["ui", "interface", "menu", "hud", "button", "click", "select", "notification"]),
    ("提示音", "提示音", ["cue", "chime", "notification", "alert", "ding", "bell", "ui"]),
    ("警報", "警报", ["alarm", "siren", "warning", "alert", "buzzer", "klaxon"]),
    ("鐘", "钟", ["bell", "chime", "gong", "toll", "clock"]),
    ("鈴", "铃", ["bell", "ring", "jingle", "chime"]),
    ("弓箭", "弓箭", ["bow", "arrow", "archery", "twang", "shoot"]),
    ("箭", "箭", ["arrow", "bow", "dart", "bolt"]),
    ("翅膀", "翅膀", ["wing", "wings", "flap", "flutter", "bird"]),
    ("心臟", "心脏", ["heartbeat", "heart", "pulse", "thump"]),
    ("心跳", "心跳", ["heartbeat", "heart", "pulse", "thump"]),
    ("鬼", "鬼", ["ghost", "spooky", "horror", "eerie", "haunt", "spirit", "whisper"]),
    ("恐怖", "恐怖", ["horror", "scary", "creepy", "eerie", "dark", "tension", "dread"]),
    ("勝利", "胜利", ["win", "victory", "fanfare", "success", "complete", "level up"]),
    ("失敗", "失败", ["lose", "fail", "defeat", "game over", "error"]),
    ("升級", "升级", ["level up", "upgrade", "power up", "achievement"]),
]

_SORTED_SFX_LEXICON = sorted(SFX_LEXICON, key=lambda item: -max(len(item[0]), len(item[1])))


def _find_uncovered_spans(text: str, sub: str, covered: list[bool]) -> list[tuple[int, int]]:
    if not sub or not text:
        return []
    spans = []
    start = 0
    sub_len = len(sub)
    while True:
        idx = text.find(sub, start)
        if idx == -1:
            break
        end = idx + sub_len
        if not all(covered[idx:end]):
            spans.append((idx, end))
        start = idx + 1
    return spans


def _mark_spans(text: str, sub: str, covered: list[bool]):
    if not sub or not text:
        return
    start = 0
    sub_len = len(sub)
    while True:
        idx = text.find(sub, start)
        if idx == -1:
            break
        for pos in range(idx, idx + sub_len):
            covered[pos] = True
        start = idx + 1


def to_simplified_chinese(text: str) -> str:
    s = text.translate(_TRAD_TO_SIMP)
    for trad, simp, _ in SFX_LEXICON:
        if trad in text:
            s = s.replace(trad, simp)
    return s


_TRANSLATE_FAIL_RETRY_SEC = 60.0
_translate_cache: dict[tuple[str, str], str] = {}
_translate_fail_at: dict[tuple[str, str], float] = {}
_TRANSLATE_CACHE_LOCK = threading.Lock()
_TRANSLATE_POOL = ThreadPoolExecutor(max_workers=4)
_expand_cache: dict[str, dict] = {}


def _google_translate_request(text: str, target_lang: str) -> str | None:
    try:
        url = (
            "https://translate.googleapis.com/translate_a/single?client=gtx"
            f"&sl=auto&tl={target_lang}&dt=t&q={urllib.parse.quote(text)}"
        )
        req = urllib.request.Request(url, headers={"User-Agent": "Mozilla/5.0"})
        with urllib.request.urlopen(req, timeout=1.5) as resp:
            data = json.loads(resp.read().decode("utf-8"))
            return "".join(part[0] for part in data[0] if part and part[0]).strip()
    except Exception:
        return None


def _google_translate(text: str, target_lang: str) -> str | None:
    key = (text, target_lang)
    with _TRANSLATE_CACHE_LOCK:
        if key in _translate_cache:
            return _translate_cache[key]
        failed_at = _translate_fail_at.get(key)
        if failed_at is not None and time.monotonic() - failed_at < _TRANSLATE_FAIL_RETRY_SEC:
            return None
    result = _google_translate_request(text, target_lang)
    with _TRANSLATE_CACHE_LOCK:
        if result:
            if len(_translate_cache) >= 2048:
                _translate_cache.clear()
            _translate_cache[key] = result
            _translate_fail_at.pop(key, None)
        else:
            _translate_fail_at[key] = time.monotonic()
    return result


def expand_query(q: str) -> dict:
    q = q.strip()
    with _TRANSLATE_CACHE_LOCK:
        cached = _expand_cache.get(q)
        if cached is not None:
            return cached
    info, translated_ok = _expand_query_uncached(q)
    if translated_ok:
        with _TRANSLATE_CACHE_LOCK:
            if len(_expand_cache) >= 512:
                _expand_cache.clear()
            _expand_cache[q] = info
    return info


def _expand_query_uncached(q: str) -> tuple[dict, bool]:
    has_cjk = any("\u4e00" <= ch <= "\u9fff" for ch in q)
    zh_hans = to_simplified_chinese(q) if has_cjk else q
    en_lex_terms = []
    kw_set = []

    def _add_kw(w: str):
        w = w.strip().lower()
        if w and len(w) >= 1 and w not in kw_set:
            kw_set.append(w)

    if has_cjk:
        _add_kw(q)
        _add_kw(zh_hans)

    q_covered = [False] * len(q)
    zh_covered = [False] * len(zh_hans)

    for trad, simp, en_list in _SORTED_SFX_LEXICON:
        hit_q = bool(
            _find_uncovered_spans(q, trad, q_covered)
            or _find_uncovered_spans(q, simp, q_covered)
        )
        hit_zh = bool(_find_uncovered_spans(zh_hans, simp, zh_covered))
        if hit_q or hit_zh:
            _mark_spans(q, trad, q_covered)
            _mark_spans(q, simp, q_covered)
            _mark_spans(zh_hans, simp, zh_covered)
            _add_kw(trad)
            _add_kw(simp)
            if en_list:
                en_lex_terms.append(en_list[0])
            for e_term in en_list:
                _add_kw(e_term)
                for sub in re.split(r"[\s\-_]+", e_term):
                    if len(sub) >= 3:
                        _add_kw(sub)

    gt_zh = None
    gt_en = None
    if has_cjk:
        fut_zh = _TRANSLATE_POOL.submit(_google_translate, q, "zh-CN")
        fut_en = _TRANSLATE_POOL.submit(_google_translate, q, "en")
        gt_zh = fut_zh.result()
        gt_en = fut_en.result()
        if gt_zh:
            zh_hans = gt_zh
            _add_kw(gt_zh)
        if gt_en and en_lex_terms:
            en = f"{gt_en}, {', '.join(en_lex_terms[:2])}"
        elif gt_en:
            en = gt_en
        elif en_lex_terms:
            en = ", ".join(en_lex_terms)
        else:
            en = q
    else:
        en = q

    stop_words = {
        "the", "sound", "of", "can", "be", "heard", "a", "an", "and", "or",
        "in", "on", "at", "to", "with", "from", "by", "for", "is", "are",
        "like", "very", "effect", "sfx", "audio", "noise",
    }
    for tok in re.split(r"[^a-zA-Z0-9\u4e00-\u9fff]+", f"{q} {en}"):
        tl = tok.lower()
        if tl and tl not in stop_words:
            if any("\u4e00" <= ch <= "\u9fff" for ch in tl) or len(tl) >= 3:
                _add_kw(tl)

    info = {
        "raw": q,
        "has_cjk": has_cjk,
        "zh_hans": zh_hans,
        "en": en,
        "keywords": kw_set,
    }
    translated_ok = (not has_cjk) or (gt_zh is not None and gt_en is not None)
    return info, translated_ok


# ============================================================================
# 模型封裝（CLAP2-Large / GLAP / Dasheng）
# ============================================================================

def _collate_naflex(items: list[dict[str, torch.Tensor]]) -> dict[str, torch.Tensor]:
    max_n = max(it["patches"].shape[0] for it in items)
    b = len(items)
    d = items[0]["patches"].shape[1]
    patches = torch.zeros((b, max_n, d), dtype=items[0]["patches"].dtype)
    coord = torch.zeros((b, max_n, 2), dtype=items[0]["patch_coord"].dtype)
    valid = torch.zeros((b, max_n), dtype=torch.bool)
    for i, it in enumerate(items):
        n = it["patches"].shape[0]
        patches[i, :n] = it["patches"]
        coord[i, :n] = it["patch_coord"]
        valid[i, :n] = it["patch_valid"]
    return {"patches": patches, "patch_coord": coord, "patch_valid": valid}


class Clap2Model:
    """LAION CLAP2-Large（32kHz, 960維，NaFlex 可變長度音訊 + 改版 ModernBERT 文字塔）。"""
    name = "clap2"
    sr = 32000

    def __init__(self, device="cuda", half_text=True, hub_id=CLAP2_MODEL):
        import open_clip
        limit_gpu_memory()
        self.device = device
        self.hub_id = hub_id
        model, preprocess = open_clip.create_model_from_pretrained(hub_id)
        self.tokenizer = open_clip.get_tokenizer(hub_id)
        model.eval()
        if half_text and device != "cpu" and hasattr(model, "text"):
            model.text.half()
            if hasattr(model, "text_projection") and isinstance(model.text_projection, torch.Tensor):
                model.text_projection.data = model.text_projection.data.half()
        self.model = model.to(device)
        seq_len = getattr(getattr(getattr(model, "audio", None), "cfg", None), "audio_seq_len", None)
        self.pp = preprocess(seq_len) if seq_len is not None else preprocess

    @torch.no_grad()
    def embed_audio(self, wavs: list[np.ndarray], max_batch: int = 12) -> np.ndarray:
        if not wavs:
            return np.zeros((0, 960), dtype=np.float32)
        prepared = [prepare_for_embedding(w, self.sr) for w in wavs]
        order = sorted(range(len(prepared)), key=lambda i: len(prepared[i]))
        results: list[np.ndarray | None] = [None] * len(prepared)

        pos = 0
        bs = min(max_batch, len(order))
        while pos < len(order):
            cur = min(bs, len(order) - pos)
            batch_idxs = order[pos : pos + cur]
            items = [self.pp((torch.from_numpy(prepared[i]).unsqueeze(0), self.sr)) for i in batch_idxs]
            batch_inp = _collate_naflex(items)
            try:
                gpu_inp = {k: v.to(self.device, non_blocking=True) for k, v in batch_inp.items()}
                vecs = l2_norm_tensor(self.model.encode_audio(gpu_inp)).cpu().numpy()
                for k_i, orig_i in enumerate(batch_idxs):
                    results[orig_i] = vecs[k_i]
                pos += cur
            except RuntimeError as ex:
                if "out of memory" in str(ex).lower() and bs > 1:
                    torch.cuda.empty_cache()
                    bs = max(1, bs // 2)
                else:
                    raise
        return l2_normalize(np.stack(results, axis=0))

    @torch.no_grad()
    def embed_text(self, texts: list[str], pre_expanded: list[dict] | None = None) -> np.ndarray:
        prompts = []
        for idx, t in enumerate(texts):
            info = pre_expanded[idx] if (pre_expanded is not None and len(pre_expanded) == len(texts)) else expand_query(t)
            en_q = info["en"].strip()
            if not en_q.lower().startswith("the sound of"):
                prompts.append(f"The sound of {en_q}.")
            else:
                prompts.append(en_q)
        toks = self.tokenizer(prompts)
        if isinstance(toks, dict):
            toks = {k: v.to(self.device) for k, v in toks.items()}
        else:
            toks = toks.to(self.device)
        e = l2_norm_tensor(self.model.encode_text(toks)).cpu().numpy()
        return l2_normalize(e)

    @torch.no_grad()
    def get_speech_anchors(self) -> np.ndarray:
        prompts = [
            "The sound of a person speaking, human speech, talking, dialogue, voice over.",
            "The sound of a man or woman talking, speaking words in a language.",
            "Human voice speaking a sentence, vocal speech, character voice line.",
        ]
        toks = self.tokenizer(prompts)
        if isinstance(toks, dict):
            toks = {k: v.to(self.device) for k, v in toks.items()}
        else:
            toks = toks.to(self.device)
        e = l2_norm_tensor(self.model.encode_text(toks)).cpu().numpy()
        return l2_normalize(e)


_GLAP_PATCH_LOCK = threading.Lock()


def _patch_glap_sonar_device():
    """修復官方 glap_model 內部 SonarTextEncoder 在 GPU 上的張量裝置對齊問題。"""
    with _GLAP_PATCH_LOCK:
        try:
            from glap_model.models.textencoders import sonar_standalone as ss
            if hasattr(ss, "SonarTextEncoder"):
                cls = ss.SonarTextEncoder
                if getattr(cls, "_device_fixed", False):
                    return
                orig_forward = cls.forward

                def safe_forward(self, padded_ids, padding_mask=None, *args, **kwargs):
                    model_dev = next(self.parameters()).device
                    if isinstance(padded_ids, torch.Tensor) and padded_ids.device != model_dev:
                        padded_ids = padded_ids.to(model_dev)
                    if isinstance(padding_mask, torch.Tensor) and padding_mask.device != model_dev:
                        padding_mask = padding_mask.to(model_dev)
                    return orig_forward(self, padded_ids, padding_mask, *args, **kwargs)

                cls.forward = safe_forward
                cls._device_fixed = True
                return
        except Exception:
            pass

        try:
            from glap_model.models.textencoders import sonar_text_encoder as ste
            target = ste.TextEncoderSonarWrapper if hasattr(ste, "TextEncoderSonarWrapper") else ste.SonarTextEncoder
            method_name = "forward" if hasattr(ste, "TextEncoderSonarWrapper") else "encode_text"
            if getattr(target, "_device_fixed", False):
                return
            orig_method = getattr(target, method_name)

            def safe_method(self, *args, **kwargs):
                with _GLAP_PATCH_LOCK:
                    model_dev = next(self.model.parameters()).device
                    orig_forward = self.model.forward

                    def safe_forward(padded_ids, padding_mask=None):
                        if isinstance(padded_ids, torch.Tensor) and padded_ids.device != model_dev:
                            padded_ids = padded_ids.to(model_dev)
                        if isinstance(padding_mask, torch.Tensor) and padding_mask.device != model_dev:
                            padding_mask = padding_mask.to(model_dev)
                        return orig_forward(padded_ids, padding_mask)

                    self.model.forward = safe_forward
                    try:
                        return orig_method(self, *args, **kwargs)
                    finally:
                        self.model.forward = orig_forward

            setattr(target, method_name, safe_method)
            target._device_fixed = True
        except Exception as e:
            print(f"[警告] GLAP 文字編碼器裝置修補失敗：{e}", flush=True)


def _load_glap_from_dir(folder: Path):
    """載入作者發布在 Hugging Face 的 safetensors 版：權重與原始 glap_checkpoint.pt 逐位元相同，只有名稱少一層 model。"""
    from dasheng.pretrained.pretrained import Dasheng
    from glap_model.models import GLAP, GLAPInference
    from glap_model.models.audioencoders import dasheng_audioencoder
    from glap_model.models.textencoders import sonar_standalone
    from safetensors.torch import load_file
    from sentencepiece import SentencePieceProcessor

    # sentencepiece 在 Windows 打不開含中文等非英文字元的路徑，改由 Python 讀進記憶體再交給它
    SentencePieceProcessor.load = lambda self, path: self.LoadFromSerializedProto(Path(path).read_bytes())
    # 套件會先下載 341 MB 的 dasheng_base.pt，接著又被下面的 GLAP 權重全部覆蓋；只建立同樣的結構就好，不連網
    dasheng_audioencoder.dasheng_base = lambda **kw: Dasheng(**{"embed_dim": 768, "depth": 12, "num_heads": 12, **kw})
    sonar_standalone.DEFAULT_CACHE_DIR = folder
    impl = GLAP(audio_encoder_args={})
    impl.load_state_dict({re.sub(r"^(audio|text)_encoder\.", r"\g<0>model.", k): v
                          for k, v in load_file(folder / GLAP_FILES[0]).items()}, strict=True)
    return GLAPInference(impl, config=None)


class GlapModel:
    """小米 GLAP (16kHz, 1024維) + 共享原生 Dasheng (16kHz, 768維純聲學骨幹)。"""
    name = "glap"
    sr = 16000

    def __init__(self, device="cuda", half_text=True):
        from glap_model import glap_inference
        limit_gpu_memory()
        self.device = device
        _patch_glap_sonar_device()
        if GLAP_DIR:
            model = _load_glap_from_dir(Path(GLAP_DIR)).eval()
        else:
            _orig = pathlib.PosixPath
            pathlib.PosixPath = pathlib.WindowsPath
            try:
                model = glap_inference().eval()
            finally:
                pathlib.PosixPath = _orig
        if half_text and device != "cpu":
            model.model_impl.text_encoder.half()
            model.model_impl.text_encoder.register_forward_hook(lambda m, i, o: o.float())
        self.model = model.to(device)

    def _prepare_batch(self, wavs: list[np.ndarray]) -> tuple[torch.Tensor, torch.Tensor]:
        prepared = [prepare_for_embedding(w, self.sr) for w in wavs]
        n = max(len(w) for w in prepared)
        batch = np.zeros((len(prepared), n), dtype=np.float32)
        lengths = []
        for i, w in enumerate(prepared):
            if len(w) < n:
                reps = (n + len(w) - 1) // len(w)
                batch[i, :] = np.tile(w, reps)[:n]
            else:
                batch[i, : len(w)] = w
            lengths.append(len(w))
        return torch.from_numpy(batch).to(self.device), torch.tensor(lengths, dtype=torch.long, device=self.device)

    @torch.no_grad()
    def embed_audio_both(self, wavs: list[np.ndarray]) -> tuple[np.ndarray, np.ndarray]:
        audio_tensor, len_tensor = self._prepare_batch(wavs)
        impl = self.model.model_impl
        dasheng_raw = impl.audio_encoder(audio_tensor, len_tensor)
        glap_raw = impl.audio_proj(dasheng_raw)
        glap_emb = l2_normalize(l2_norm_tensor(glap_raw).cpu().numpy())
        dasheng_emb = l2_normalize(l2_norm_tensor(dasheng_raw).cpu().numpy())
        return glap_emb, dasheng_emb

    @torch.no_grad()
    def embed_audio(self, wavs: list[np.ndarray]) -> np.ndarray:
        g, _ = self.embed_audio_both(wavs)
        return g

    @torch.no_grad()
    def embed_text(self, texts: list[str], pre_expanded: list[dict] | None = None) -> np.ndarray:
        zh_prompts, en_prompts, has_cjk_flags = [], [], []
        for idx, t in enumerate(texts):
            info = pre_expanded[idx] if (pre_expanded is not None and len(pre_expanded) == len(texts)) else expand_query(t)
            has_cjk_flags.append(info["has_cjk"])
            zh_s = info["zh_hans"].strip()
            if "声音" not in zh_s and "声" not in zh_s:
                zh_prompts.append(f"听到{zh_s}的声音。")
            else:
                zh_prompts.append(f"听到{zh_s}。" if not zh_s.startswith("听到") else zh_s)
            en_s = info["en"].strip()
            if not en_s.lower().startswith("the sound of"):
                en_prompts.append(f"The sound of {en_s} can be heard.")
            else:
                en_prompts.append(en_s)

        e_en = l2_normalize(
            self.model.encode_text(en_prompts, device=self.device, source_lang="eng_Latn").float().cpu().numpy()
        )
        if any(has_cjk_flags):
            e_zh = l2_normalize(
                self.model.encode_text(zh_prompts, device=self.device, source_lang="zho_Hans").float().cpu().numpy()
            )
            return l2_normalize(0.55 * e_en + 0.45 * e_zh)
        return e_en

    @torch.no_grad()
    def get_speech_anchors(self) -> np.ndarray:
        en_speech = [
            "The sound of a person speaking, human speech, dialogue, talking can be heard.",
            "The sound of a man or woman talking, voice over, speaking words can be heard.",
            "A person is speaking.",
        ]
        zh_speech = [
            "听到人说话的声音，台词语音，人物对话。",
            "听到男人或女人讲话的声音，人声配音。",
            "有人在说话。",
        ]
        e_en = l2_normalize(
            self.model.encode_text(en_speech, device=self.device, source_lang="eng_Latn").float().cpu().numpy()
        )
        e_zh = l2_normalize(
            self.model.encode_text(zh_speech, device=self.device, source_lang="zho_Hans").float().cpu().numpy()
        )
        e_mix = l2_normalize(0.5 * e_en + 0.5 * e_zh)
        return np.concatenate([e_en, e_zh, e_mix], axis=0)


class DashengModel:
    """直接共用 GlapModel 的原生 Dasheng 聲學骨幹（0 額外 VRAM）。"""
    name = "dasheng"
    sr = 16000

    def __init__(self, device="cuda", shared_glap: GlapModel | None = None):
        self.device = device
        if shared_glap is not None:
            self.encoder = shared_glap.model.model_impl.audio_encoder
        else:
            from dasheng import dasheng_base
            limit_gpu_memory()
            self.encoder = dasheng_base().to(device).eval()
            self.encoder.outputlayer = torch.nn.Identity()

    @torch.no_grad()
    def embed_audio(self, wavs: list[np.ndarray]) -> np.ndarray:
        prepared = [prepare_for_embedding(w, self.sr) for w in wavs]
        n = max(len(w) for w in prepared)
        batch = np.zeros((len(prepared), n), dtype=np.float32)
        for i, w in enumerate(prepared):
            if len(w) < n:
                reps = (n + len(w) - 1) // len(w)
                batch[i, :] = np.tile(w, reps)[:n]
            else:
                batch[i, : len(w)] = w
        out = self.encoder(torch.from_numpy(batch).to(self.device))
        if out.ndim == 3:
            out = out.mean(dim=1)
        return l2_normalize(l2_norm_tensor(out).cpu().numpy())
