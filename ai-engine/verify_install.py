"""安裝後檢查：載入全部模型並實際計算一次聲音與文字，最後一行輸出 JSON 結果給聲淵讀取。"""
import json
import socket
import sys


def _no_network(*args, **kwargs):
    raise OSError("AI 安裝檢查時不應該連網：下載清單可能漏了檔案")


def main() -> dict:
    socket.getaddrinfo = _no_network
    import numpy as np
    import torch

    from engine_core import Clap2Model, GlapModel, missing_models

    missing = missing_models()
    if missing:
        raise RuntimeError("缺少 AI 模型：" + "、".join(missing))

    device = "cuda" if torch.cuda.is_available() else "cpu"
    noise = np.random.default_rng(0).standard_normal(32000).astype(np.float32) * 0.1
    vectors = []
    glap = GlapModel(device=device)
    vectors += glap.embed_audio_both([noise])
    vectors.append(glap.embed_text(["雨聲"]))
    del glap
    if device == "cuda":
        torch.cuda.empty_cache()
    clap2 = Clap2Model(device=device)
    vectors += [clap2.embed_audio([noise]), clap2.embed_text(["rain"])]
    if not all(np.isfinite(v).all() and np.abs(v).sum() > 0 for v in vectors):
        raise RuntimeError("模型計算結果不正確")
    return {"ok": True, "device": device, "gpu": torch.cuda.get_device_name(0) if device == "cuda" else ""}


if __name__ == "__main__":
    try:
        result = main()
    except Exception as ex:
        result = {"ok": False, "error": f"{type(ex).__name__}: {ex}"}
    print(json.dumps(result, ensure_ascii=False), flush=True)
    sys.exit(0 if result["ok"] else 1)
