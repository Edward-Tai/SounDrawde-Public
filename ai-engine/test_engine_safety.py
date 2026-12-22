"""音匣 Python AI 引擎安全性與邊界回歸測試（免載入大模型，離線快速執行）。"""
import io
import sys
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


if __name__ == "__main__":
    unittest.main()
