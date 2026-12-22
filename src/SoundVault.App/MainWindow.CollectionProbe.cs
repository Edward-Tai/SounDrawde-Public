using System;
using System.Linq;
using SoundVault.App.Models;
using SoundVault.App.Services;

namespace SoundVault.App;

/// <summary>自测（SV_COLLFILTER_TEST=1）：临时建个群组，看「只看 UCS」过滤前后条数。</summary>
public partial class MainWindow
{
    internal void RunCollectionFilterProbe()
    {
        if (Environment.GetEnvironmentVariable("SV_COLLFILTER_TEST") != "1") return;

        try
        {
            if (_all.Count == 0) { Services.Log.Info("群组过滤自测", "没有音效，跳过"); return; }

            var col = new Collection { Id = "probe-" + Guid.NewGuid().ToString("N").Substring(0, 6), Name = "过滤自测" };
            col.Paths.AddRange(_all.Take(20).Select(a => a.FilePath));
            _store.Collections.Add(col);

            _collectionUcsFilter = "";
            LoadCollectionView(col, null);
            int all = _view.Count;

            _collectionUcsFilter = "FOLEY";
            LoadCollectionView(col, null);
            int foley = _view.Count;

            _collectionUcsFilter = "UNCATEGORIZED";
            LoadCollectionView(col, null);
            int uncat = _view.Count;

            _collectionUcsFilter = "";
            LoadCollectionView(col, null);
            int cleared = _view.Count;

            Services.Log.Info("群组过滤自测", $"群组 20 条：不过滤={all} 只看FOLEY={foley} 只看未分类={uncat} 清除后={cleared}");

            _store.Collections.Remove(col);
        }
        catch (Exception ex) { Services.Log.Warn("群组过滤自测", "异常", ex); }
    }
}
