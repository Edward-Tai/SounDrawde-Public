"""產生 ai-engine/packages.lock.json：聲淵替使用者安裝 AI 時的下載清單（網址、大小、SHA-256 全部固定）。

只查詢清單，不下載套件本體。requirements.txt 或下面的模型有變動時重跑，並把 LOCK_VERSION 加一：
    ai-engine\\.venv\\Scripts\\python.exe tools\\ai-lock\\make_lock.py
"""
import json
import re
import urllib.parse
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from packaging.tags import cpython_tags, compatible_tags
from packaging.utils import parse_wheel_filename

LOCK_VERSION = 1          # 改變後，已安裝的電腦會要求更新 AI 元件
ROOT = Path(__file__).resolve().parents[2]
REQ = ROOT / "ai-engine" / "requirements.txt"
OUT = ROOT / "ai-engine" / "packages.lock.json"

PYTHON_RELEASE = "20261215"
PYTHON_FILE = f"cpython-3.12.16+{PYTHON_RELEASE}-x86_64-pc-windows-msvc-install_only_stripped.tar.gz"

CLAP2_REPO, CLAP2_REV = "laion/clap2-large-audioxl-s1B", "38a427312cb449e7e07ded2f79c3ccbec3d5c727"
CLAP2_DIR = f"huggingface/hub/models--{CLAP2_REPO.replace('/', '--')}"
GLAP_REV = "79b13014511e2d5628cb57c4712a90edd19cebbd"

# (顯示名稱, 存放位置, 網址, SHA-256)
MODELS = [
    *[("CLAP2", f"{CLAP2_DIR}/snapshots/{CLAP2_REV}/{f}",
       f"https://huggingface.co/{CLAP2_REPO}/resolve/{CLAP2_REV}/{f}", sha) for f, sha in (
        ("open_clip_config.json", "86517d4ea44c734abe3210068c4eadf8cbf923a418c486b01a81b40889fdf9c3"),
        ("open_clip_tiktoken/r50k_base.json", "0172ba9f641bb36aa5741bc3263a03f157e8d4bf84daf216b7491074edf5026f"),
        ("open_clip_tiktoken/r50k_base.tiktoken", "306cd27f03c1a714eca7108e03d66b7dc042abe8c258b44c199a7ed9838dd930"),
        ("open_clip_model.safetensors", "a4d87ec550268146248d37ffdfc13ecf069afab4e16da7f652a7873f62aed09e"))],
    # 作者在 Zenodo 也有 glap_checkpoint.pt（引擎開發環境用的），但速度只有約 0.3 MB/s；這份的權重逐位元相同
    *[("GLAP", f"glap/{f}", f"https://huggingface.co/mispeech/GLAP/resolve/{GLAP_REV}/{f}", sha) for f, sha in (
        ("sentencepiece.source.256000.model", "14bb8dfb35c0ffdea7bc01e56cea38b9e3d5efcdcb9c251d6b40538e1aab555a"),
        ("model.safetensors", "ee8fd92bba30d03b4c31c624739b1599a222506f0e045cde7cb51c34e3223864"))],
]

# 出處：winget-pkgs 的 Microsoft.VCRedist.2015+.x64 14.52.37029.0
VCREDIST_SHA = "9c02c9ed120f671b900e6b9471d890e3b2414117a7e53f4ae2e855466fa2b7c9"
VCREDIST_URL = ("https://download.visualstudio.microsoft.com/download/pr/78d061c5-9ef3-42ab-98ed-3309d1095dc4/"
                f"{VCREDIST_SHA.upper()}/VC_redist.x64.exe")

TAGS = list(cpython_tags((3, 12), platforms=["win_amd64"])) + list(compatible_tags((3, 12), "cp312", ["win_amd64"]))
RANK = {t: i for i, t in enumerate(TAGS)}


def get(url: str) -> bytes:
    with urllib.request.urlopen(urllib.request.Request(url, headers={"User-Agent": "lock-tool"}), timeout=60) as r:
        return r.read()


def size_of(url: str) -> int:
    with urllib.request.urlopen(urllib.request.Request(url, method="HEAD", headers={"User-Agent": "lock-tool"}), timeout=60) as r:
        return int(r.headers["Content-Length"])


def rank(filename: str) -> int | None:
    ranks = [RANK[t] for t in parse_wheel_filename(filename)[3] if t in RANK]
    return min(ranks) if ranks else None


def item(name: str, url: str, sha: str, size: int | None = None) -> dict:
    assert re.fullmatch(r"[0-9a-f]{64}", sha), (name, sha)
    return {"name": name, "url": url, "size": size or size_of(url), "sha256": sha}


def from_pypi(req: str) -> dict:
    name, version = req.split("==")
    files = json.loads(get(f"https://pypi.org/pypi/{name}/{version}/json"))["urls"]
    wheels = [(r, f) for f in files if f["packagetype"] == "bdist_wheel" and (r := rank(f["filename"])) is not None]
    if not wheels:
        raise SystemExit(f"{req} 沒有 Windows Python 3.12 的 wheel")
    best = min(wheels, key=lambda x: x[0])[1]
    return item(best["filename"], best["url"], best["digests"]["sha256"], best["size"])


def from_pytorch(package: str, version: str, flavor: str) -> dict:
    page = get(f"https://download.pytorch.org/whl/{flavor}/{package}/").decode()
    want = f"{package}-{version}+{flavor}-cp312-cp312-win_amd64.whl"
    for href, sha in re.findall(r'href="([^"#]+)#sha256=([0-9a-f]{64})"', page):
        if urllib.parse.unquote(href.rsplit("/", 1)[-1]) == want:
            # 索引頁給的是 CDN 網域，改用官方主網域比較不會失效
            return item(want, f"https://download.pytorch.org/whl/{flavor}/{urllib.parse.quote(want)}", sha)
    raise SystemExit(f"找不到 {want}")


def python_item() -> dict:
    base = f"https://github.com/astral-sh/python-build-standalone/releases/download/{PYTHON_RELEASE}"
    for line in get(f"{base}/SHA256SUMS").decode().splitlines():
        sha, _, name = line.partition("  ")
        if name == PYTHON_FILE:
            return item(name, f"{base}/{urllib.parse.quote(name)}", sha)
    raise SystemExit("SHA256SUMS 裡沒有 " + PYTHON_FILE)


def main() -> None:
    reqs = [s for line in REQ.read_text(encoding="utf-8").splitlines()
            if "==" in (s := line.strip()) and not s.startswith(("#", "pip=="))]
    torch_reqs = [r.partition("+")[0].split("==") for r in reqs if "+cu" in r]
    with ThreadPoolExecutor(8) as pool:
        common = list(pool.map(from_pypi, [r for r in reqs if "+cu" not in r]))
        gpu = list(pool.map(lambda r: from_pytorch(*r, "cu128"), torch_reqs))
        cpu = list(pool.map(lambda r: from_pytorch(*r, "cpu"), torch_reqs))
        models = list(pool.map(lambda m: {**item(m[0], m[2], m[3]), "path": m[1]}, MODELS))

    lock = {
        "version": LOCK_VERSION,
        "python": python_item(),
        "vcredist": item("VC_redist.x64.exe", VCREDIST_URL, VCREDIST_SHA),
        "common": common, "gpu": gpu, "cpu": cpu, "models": models,
        "refs": {f"{CLAP2_DIR}/refs/main": CLAP2_REV},
    }
    OUT.write_text(json.dumps(lock, ensure_ascii=False, indent=1) + "\n", encoding="utf-8", newline="\n")
    mb = lambda xs: sum(x["size"] for x in xs) / 1e6
    print(f"套件 {len(common)} 個 {mb(common):.0f} MB；GPU {mb(gpu):.0f} MB；CPU {mb(cpu):.0f} MB；模型 {mb(models):.0f} MB；Python {mb([lock['python']]):.0f} MB")


if __name__ == "__main__":
    main()
