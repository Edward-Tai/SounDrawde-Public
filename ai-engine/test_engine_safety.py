"""聲淵 Python AI 引擎安全性與邊界回歸測試（免載入大模型，離線快速執行）。"""
import io
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import numpy as np
import torch

HERE = Path(__file__).parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))

import engine_core
import index as idx_mod
import server as srv_mod


class EngineSafetyTests(unittest.TestCase):
    def test_audio_exts_include_m4a_and_opus(self):
        self.assertIn(".m4a", engine_core.AUDIO_EXTS)
        self.assertIn(".opus", engine_core.AUDIO_EXTS)

    def test_safe_float_preserves_zero(self):
        self.assertEqual(srv_mod._safe_float("0", 0.30, 0.0, 2.0), 0.0)
        self.assertEqual(srv_mod._safe_float("0.0", 1.0, 0.0, 5.0), 0.0)
        self.assertEqual(srv_mod._safe_float(None, 0.30, 0.0, 2.0), 0.30)

    def test_fuse_text_search_aligned_and_unaligned(self):
        # 1) 對齊模式（且各自 excl 獨立生效）
        raw_same = ["a.wav", "b.wav", "c.wav"]
        c_e = {"raw_paths": raw_same, "base_paths": raw_same, "clip_meta": [(0.0, 1.0)] * 3}
        g_e = {"raw_paths": raw_same, "base_paths": raw_same, "clip_meta": [(0.0, 1.0)] * 3}
        c_tup = (np.array([0.9, 0.3, 0.8], np.float32), np.array([0.8, 0.2, 0.7], np.float32), np.zeros(3, np.float32), np.array([False, False, True]))
        g_tup = (np.array([0.7, 0.9, 0.1], np.float32), np.array([0.6, 0.8, 0.1], np.float32), np.zeros(3, np.float32), np.array([False, False, False]))
        hits = srv_mod._fuse_text_search_results(
            c_e, g_e, c_tup, g_tup, k=3, top_sets={"clap2": {"a.wav"}, "glap": {"a.wav"}}, to_full_path=lambda p: p
        )
        # c.wav 被 c_excl[2]=True 遮蔽為 -1e9，應正確排除於結果外
        self.assertEqual([h["rel_path"] for h in hits], ["a.wav", "b.wav"])

        # 2) 未對齊模式（長度不同，不應拋 ValueError）
        c_paths = ["a.wav", "b.wav", "only_c.wav"]
        g_paths = ["b.wav", "a.wav"]
        c_e2 = {"raw_paths": c_paths, "base_paths": c_paths, "clip_meta": [(0.0, 1.0)] * 3}
        g_e2 = {"raw_paths": g_paths, "base_paths": g_paths, "clip_meta": [(0.0, 1.0)] * 2}
        c_tup2 = (np.array([0.9, 0.2, 0.5], np.float32), np.array([0.9, 0.2, 0.5], np.float32), np.zeros(3, np.float32), None)
        g_tup2 = (np.array([0.1, 0.95], np.float32), np.array([0.1, 0.95], np.float32), np.zeros(2, np.float32), None)
        hits2 = srv_mod._fuse_text_search_results(
            c_e2, g_e2, c_tup2, g_tup2, k=3, top_sets={"clap2": {"a.wav"}, "glap": {"a.wav"}}, to_full_path=lambda p: p
        )
        self.assertEqual({h["rel_path"] for h in hits2}, {"a.wav", "b.wav", "only_c.wav"})
        self.assertEqual(hits2[0]["rel_path"], "a.wav")

    def test_pairwise_dup_scan_chunked_matches_full(self):
        rng = np.random.default_rng(42)
        vecs = rng.standard_normal((15, 8)).astype(np.float32)
        vecs[3] = vecs[0] * 1.001  # 高度相似
        vecs[12] = vecs[7] * 0.999
        vecs /= np.linalg.norm(vecs, axis=1, keepdims=True)
        paths = [f"p{i}.wav" for i in range(15)]

        pairs_full = srv_mod._pairwise_dup_scan(
            vecs, vecs, paths, paths, same_set=True, threshold=0.98,
            dev=torch.device("cpu"), calc_dtype=torch.float32, block_q=512, block_c=65536
        )
        pairs_chunked = srv_mod._pairwise_dup_scan(
            vecs, vecs, paths, paths, same_set=True, threshold=0.98,
            dev=torch.device("cpu"), calc_dtype=torch.float32, block_q=4, block_c=5
        )
        set_full = {(a, b) for a, b, _ in pairs_full}
        set_chunked = {(a, b) for a, b, _ in pairs_chunked}
        self.assertEqual(set_full, set_chunked)
        self.assertIn(("p0.wav", "p3.wav"), set_chunked)
        self.assertIn(("p7.wav", "p12.wav"), set_chunked)

    def test_bulk_change_guard_not_bypassed_without_force_delete(self):
        fake_stdin = io.StringIO("")
        fake_stdin.isatty = lambda: False  # type: ignore[attr-defined]
        with mock.patch.object(sys, "stdin", fake_stdin):
            self.assertFalse(idx_mod._should_allow_bulk_change("confirm?", force_delete=False))
            self.assertTrue(idx_mod._should_allow_bulk_change("confirm?", force_delete=True))

    def test_bulk_change_guard_never_prompts_in_background(self):
        # 背景啟動時 isatty 仍可能為 True，不可因此等待鍵盤輸入
        fake_stdin = io.StringIO("y\n")
        fake_stdin.isatty = lambda: True  # type: ignore[attr-defined]
        with mock.patch.object(sys, "stdin", fake_stdin), mock.patch("builtins.input", side_effect=AssertionError("不應詢問")):
            self.assertFalse(idx_mod._should_allow_bulk_change("confirm?", force_delete=False, interactive=False))
        with mock.patch.object(sys, "stdin", fake_stdin), mock.patch("builtins.input", return_value="y"):
            self.assertTrue(idx_mod._should_allow_bulk_change("confirm?", force_delete=False))

    def test_select_retry_failed_files_picks_modified(self):
        failed = ["unchanged.wav", "fixed.wav"]
        old_stats = {"unchanged.wav": [100, 1000], "fixed.wav": [100, 1000]}
        cur_stats = {"unchanged.wav": [100, 1000], "fixed.wav": [200, 1500]}
        self.assertEqual(
            idx_mod._select_retry_failed_files(failed, old_stats, cur_stats, retry_failed=False),
            ["fixed.wav"],
        )
        self.assertEqual(
            idx_mod._select_retry_failed_files(failed, old_stats, cur_stats, retry_failed=True),
            failed,
        )


class ShortAudioTests(unittest.TestCase):
    """極短音效（按鈕音、鼓點）也要能分析，抽不出片段時要說明原因。"""

    def _wav(self, ms: float, amp: float, sr: int = 44100) -> str:
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        path = str(Path(tmp.name) / "短音.wav")
        t = np.arange(int(sr * ms / 1000)) / sr
        engine_core.sf.write(path, (amp * np.sin(2 * np.pi * 1000 * t)).astype(np.float32), sr, subtype="PCM_24")
        return path

    def test_short_audio_yields_one_whole_clip(self):
        for ms in (12, 21, 46.7, 49.6, 55):
            path = self._wav(ms, 0.8)
            clips = engine_core.load_audio_clips_multi_sr(path, srs=(48000, 32000, 16000))
            self.assertEqual(len(clips), 1, ms)
            self.assertFalse(clips[0]["is_subclip"])
            for sr, w in clips[0]["wavs"].items():
                self.assertAlmostEqual(len(w) / sr * 1000, ms, delta=1)
                self.assertTrue(np.isfinite(engine_core.prepare_for_embedding(w, sr)).all())
            self.assertIsNotNone(engine_core.load_audio_region_multi_sr(path, 0.0, None))

    def test_failure_reason_is_specific(self):
        for path, reason in ((self._wav(5, 0.8), "太短（5 毫秒）"), (self._wav(500, 1e-7), "無聲"), ("Z:\\沒有這個檔.wav", "無法解碼")):
            self.assertEqual(engine_core.load_audio_clips_multi_sr(path), [])
            self.assertEqual(engine_core.explain_no_clips(path), reason)


class DownmixTests(unittest.TestCase):
    """左右反相的音檔平均後會抵銷，要改取較大聲的聲道。"""

    def setUp(self):
        self.tone = (0.5 * np.sin(np.arange(24000) * 0.05)).astype(np.float32)

    def test_opposite_phase_uses_louder_channel(self):
        quiet = np.stack([self.tone, -self.tone * 0.9999], axis=1)
        np.testing.assert_array_equal(engine_core._to_mono(quiet), self.tone)
        np.testing.assert_array_equal(engine_core._to_mono(quiet[:, ::-1]), self.tone)

    def test_normal_audio_is_unchanged(self):
        for data in (np.stack([self.tone, self.tone * 0.2], axis=1), np.stack([self.tone, -self.tone * 0.9], axis=1), self.tone[:, None]):
            np.testing.assert_array_equal(engine_core._to_mono(data), data.mean(axis=1))

    def test_silence_stays_silent(self):
        self.assertEqual(float(np.abs(engine_core._to_mono(np.zeros((100, 2), np.float32))).max()), 0.0)

    def test_opposite_phase_file_yields_clips_with_both_decoders(self):
        import soundfile as sf
        with tempfile.TemporaryDirectory() as tmp:
            path = str(Path(tmp) / "反相.wav")
            sf.write(path, np.stack([self.tone, -self.tone], axis=1), 48000, subtype="FLOAT")
            self.assertTrue(engine_core.load_audio_clips_multi_sr(path))
            if engine_core.FFMPEG:
                with mock.patch.object(engine_core.sf, "info", side_effect=RuntimeError):
                    self.assertTrue(engine_core.load_audio_clips_multi_sr(path))


class MultiLibraryTests(unittest.TestCase):
    """聲淵管理的多音效庫：路徑對應、離線保留與移除。"""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        root = Path(self.tmp.name)
        self.a, self.b, self.nested = root / "A", root / "B", root / "A" / "Inner"
        for d in (self.a, self.b, self.nested):
            d.mkdir(parents=True)
        (self.a / "one.wav").write_bytes(b"1")
        (self.nested / "two.wav").write_bytes(b"22")
        (self.b / "three.wav").write_bytes(b"333")
        self.out = root / "index"

    def _use(self, *libs):
        p = mock.patch.object(engine_core, "LIBRARIES", [(f"@{k}\\", str(d)) for k, d in libs])
        libs_list = p.start()
        self.addCleanup(p.stop)
        for mod in (engine_core, idx_mod):
            for name, val in (("LIBRARIES", libs_list), ("APP_MODE", True)):
                q = mock.patch.object(mod, name, val)
                q.start()
                self.addCleanup(q.stop)

    def test_path_round_trip_picks_innermost_library(self):
        self._use(("A", self.a), ("Inner", self.nested))
        full = str(self.nested / "two.wav")
        self.assertEqual(engine_core.to_rel_path(full), "@Inner\\two.wav")
        self.assertEqual(engine_core.to_full_path("@Inner\\two.wav"), full)
        self.assertEqual(engine_core.to_full_path("@Gone\\x.wav"), "")
        self.assertIsNone(engine_core.to_rel_path(str(self.b / "three.wav")))
        self.assertEqual(engine_core.strip_prefix("@Inner\\sub\\two.wav"), "sub\\two.wav")

    def test_scan_skips_nested_library_and_reports_offline(self):
        self._use(("A", self.a), ("Inner", self.nested), ("X", self.a / "missing"))
        stats, offline = idx_mod.scan_library_stats()
        self.assertEqual(set(stats), {"@A\\one.wav", "@Inner\\two.wav"})
        self.assertEqual(offline, ["@X\\"])

    def _plan(self, purge=False, **kw):
        """以假索引跑比對流程，回傳要計算與要移除的檔案。"""
        for m in idx_mod.ALL_MODELS:
            (self.out / m).mkdir(parents=True, exist_ok=True)
            (self.out / m / "paths.json").write_text(json.dumps(["@A\\one.wav", "@B\\three.wav"]), encoding="utf-8")
        got = {}

        def fake(out_root):
            got.update(json.loads((out_root / idx_mod.PENDING_DIR / "plan.json").read_text(encoding="utf-8")))

        with mock.patch.object(idx_mod, "_execute_update_plan", fake):
            idx_mod._run_update(self.out, purge_removed=purge, **kw)
        return got.get("embed", []), got.get("drop", [])

    def test_scan_includes_file_named_only_extension(self):
        (self.a / ".WAV").write_bytes(b"x")
        self._use(("A", self.a))
        self.assertIn("@A\\.WAV", idx_mod.scan_library_stats()[0])

    def test_offline_library_keeps_its_index(self):
        self._use(("A", self.a), ("B", self.b / "unplugged"))
        self.assertEqual(self._plan(), (["@A\\Inner\\two.wav"], []))

    def test_removed_library_dropped_only_after_consent(self):
        self._use(("A", self.a))
        self.assertEqual(self._plan()[1], [])
        self.assertEqual(self._plan(purge=True)[1], ["@B\\three.wav"])

    def test_failed_files_retried_once_after_rules_change(self):
        self._use(("A", self.a), ("B", self.b))
        self._plan()
        idx_mod.shutil.rmtree(self.out / idx_mod.PENDING_DIR)
        stats, _ = idx_mod.scan_library_stats()
        idx_mod._save_stats(self.out, stats)
        (self.out / "targets.txt").write_text("\n".join(stats), encoding="utf-8")
        self.assertEqual(self._plan(), (["@A\\Inner\\two.wav"], []))      # 舊索引：先前失敗的檔案重試
        plan = json.loads((self.out / idx_mod.PENDING_DIR / "plan.json").read_text(encoding="utf-8"))
        self.assertEqual(plan["decode_rules"], idx_mod.DECODE_RULES)
        idx_mod.shutil.rmtree(self.out / idx_mod.PENDING_DIR)
        (self.out / idx_mod.DECODE_RULES_FILE).write_text(str(idx_mod.DECODE_RULES), encoding="utf-8")
        self.assertEqual(self._plan(), ([], []))                            # 已用新規則試過：不再重複

    def test_background_bulk_change_asks_app_and_force_only_removes(self):
        self._use(("A", self.a), ("B", self.b))
        (self.b / "three.wav").unlink()
        (self.b / "four.wav").write_bytes(b"4444")
        self.out.mkdir()
        idx_mod._save_stats(self.out, {"@A\\one.wav": [999, 1], "@B\\three.wav": [3, 1]})     # one.wav 視為已變更
        tty = io.StringIO("")
        tty.isatty = lambda: True  # type: ignore[attr-defined]
        with mock.patch.object(sys, "stdin", tty), mock.patch.object(idx_mod, "MODIFIED_CONFIRM_MIN", 0), \
                mock.patch("builtins.input", side_effect=AssertionError("不應詢問")):
            self.assertEqual(self._plan(auto_yes=True), ([], []))
            st = json.loads((self.out / idx_mod.STATUS_FILE).read_text(encoding="utf-8"))
            self.assertEqual((st["state"], st["confirm"], st["total"]), ("error", "removed", 1))
            # 同意移除後：只移除消失的音檔，大量變更的仍不重算
            self.assertEqual(self._plan(auto_yes=True, force_delete=True),
                             (["@A\\Inner\\two.wav", "@B\\four.wav"], ["@B\\three.wav"]))

    def test_interrupted_commit_is_finished_on_next_run(self):
        self._use(("A", self.a))
        pending = self.out / idx_mod.PENDING_DIR
        pending.mkdir(parents=True)
        (pending / "plan.json").write_text(
            json.dumps({"models": list(idx_mod.ALL_MODELS), "embed": ["@A\\one.wav"], "drop": [], "fresh": True}), encoding="utf-8")
        (pending / idx_mod.STATS_FILE).write_text(json.dumps({"@A\\one.wav": [1, 1]}), encoding="utf-8")
        for m in idx_mod.ALL_MODELS:
            idx_mod._stage_index(self.out / m, np.ones((1, 4), np.float16), ["@A\\one.wav"])
        (pending / idx_mod.COMMIT_FILE).write_text("", encoding="utf-8")
        # 第一個模型只換了一個檔案就中斷
        first = self.out / idx_mod.ALL_MODELS[0]
        os.replace(first / "_stage" / "embeddings.npy", first / "embeddings.npy")

        idx_mod._execute_update_plan(self.out)
        for m in idx_mod.ALL_MODELS:
            self.assertEqual(json.loads((self.out / m / "paths.json").read_text(encoding="utf-8")), ["@A\\one.wav"])
            self.assertTrue((self.out / m / "embeddings.npy").exists())
        self.assertFalse(pending.exists())
        self.assertTrue((self.out / idx_mod.LIBRARIES_FILE).exists())

    def test_missing_models_checks_installed_files(self):
        hub, glap = (Path(self.tmp.name) / n for n in ("hub", "glap"))
        snap = hub / "models--laion--clap2-large-audioxl-s1B" / "snapshots" / "rev"
        for d in (snap, glap):
            d.mkdir(parents=True)
        with mock.patch("huggingface_hub.constants.HF_HUB_CACHE", str(hub)), \
                mock.patch.object(engine_core, "CLAP2_MODEL", "hf-hub:laion/clap2-large-audioxl-s1B"), \
                mock.patch.object(engine_core, "GLAP_DIR", str(glap)):
            (snap / "open_clip_config.json").write_text("{}")   # 只有小檔、權重還沒下載完
            self.assertEqual(engine_core.missing_models(), ["CLAP2-Large", "GLAP"])
            (snap / "open_clip_model.safetensors").write_bytes(b"x")
            (glap / "model.safetensors").write_bytes(b"x")
            self.assertEqual(engine_core.missing_models(), ["GLAP"])   # 缺斷詞檔
            (glap / "sentencepiece.source.256000.model").write_bytes(b"x")
            self.assertEqual(engine_core.missing_models(), [])


if __name__ == "__main__":
    unittest.main()
