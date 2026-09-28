#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/LineEditSession.cs
// 层级: UI 层 — WPF 服务
// 作用: 产线配置页的编辑会话——一份可以随便改的深拷贝，外加每条产线开始编辑时的原样。
//
// 为什么要有草稿:
//   产线配置页此前直接改 LineConfigStore 里的对象，而 MES 监控与下发读的是同一批：
//     · 改到一半、还没点保存的点位，MES 页按「启动」时就已经在用了；
//     · 下发的保持循环在后台线程遍历工站列表，界面线程同时在增删，会抛「集合已修改」；
//     · MES 页刚改了离散设备，配置页一保存，就用自己手上那份把它整条盖掉。
//   现在配置页改草稿，保存时只提交改过的那几条，并检查编辑期间有没有被别处保存过。
//
// 「原样」用来回答两个问题:
//   这条改没改（没改的不提交）；存储里那份在我编辑期间有没有被别处保存过（有就不覆盖）。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using CommunicationKernel.UI.Wpf.Domain.Models;

namespace CommunicationKernel.UI.Wpf.Services
{
    /// <summary>保存一次编辑会话的结果。三个清单里都是产线 Id。</summary>
    public sealed class LineCommitResult
    {
        /// <param name="saved">保存了的。</param>
        /// <param name="conflicted">编辑期间被别处保存过、因此没有保存的。</param>
        /// <param name="gone">编辑期间被别处删掉、因此没有保存的。</param>
        public LineCommitResult(IReadOnlyList<string> saved, IReadOnlyList<string> conflicted, IReadOnlyList<string> gone)
        {
            Saved = saved;
            Conflicted = conflicted;
            Gone = gone;
        }

        /// <summary>保存了的。</summary>
        public IReadOnlyList<string> Saved { get; }

        /// <summary>编辑期间被别处保存过（例如 MES 页改了离散设备）、因此没有保存的。</summary>
        public IReadOnlyList<string> Conflicted { get; }

        /// <summary>编辑期间被别处删掉、因此没有保存的。</summary>
        public IReadOnlyList<string> Gone { get; }

        /// <summary>有没有没保存成的。</summary>
        public bool HasProblems => Conflicted.Count > 0 || Gone.Count > 0;
    }

    /// <summary>
    /// 产线编辑会话。由 <see cref="LineConfigStore.BeginEdit"/> 创建。
    /// </summary>
    /// <remarks>只在界面线程上用；不是线程安全的（它本来就只属于配置页）。</remarks>
    public sealed class LineEditSession
    {
        /// <summary>所属存储。</summary>
        private readonly LineConfigStore _store;

        /// <summary>草稿，顺序即左栏顺序。</summary>
        private readonly List<LineInfo> _drafts = new List<LineInfo>();

        /// <summary>每条产线开始编辑时（或上次保存后）的原样，Key = 产线 Id。</summary>
        private readonly Dictionary<string, string> _baseline = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <param name="store">所属存储。</param>
        /// <param name="published">存储里当前已发布的产线。</param>
        internal LineEditSession(LineConfigStore store, IEnumerable<LineInfo> published)
        {
            _store = store;
            foreach (LineInfo line in published) Adopt(line);
        }

        /// <summary>草稿。可以直接改，改完调 <see cref="Save"/>。</summary>
        public IReadOnlyList<LineInfo> Lines => _drafts;

        /// <summary>按 Id 取草稿。</summary>
        public LineInfo Get(string id) =>
            _drafts.FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.Ordinal));

        /// <summary>有没有还没保存的改动。</summary>
        public bool IsDirty => _drafts.Any(IsChanged);

        /// <summary>
        /// 保存改过的那几条。
        /// </summary>
        /// <remarks>
        /// 只提交改过的：没改的也提交的话，别处刚保存的那条会被
        /// 我这份开页时的旧副本盖掉，而我根本没碰过它。
        /// </remarks>
        public LineCommitResult Save()
        {
            List<(LineInfo Draft, string Baseline)> changed = _drafts
                .Where(IsChanged)
                .Select(d => (d, _baseline.TryGetValue(d.Id, out string b) ? b : string.Empty))
                .ToList();

            LineCommitResult r = _store.Commit(changed);

            // 存进去了的，原样随之更新：再点一次保存不会重复提交，也不会误报冲突
            foreach ((LineInfo draft, string _) in changed)
            {
                if (r.Saved.Contains(draft.Id))
                    _baseline[draft.Id] = LineConfigStore.Json(draft);
            }
            return r;
        }

        /// <summary>新建一条产线（立即保存）并加入草稿。</summary>
        /// <returns>新产线的草稿。</returns>
        public LineInfo AddLine(string name) => Adopt(_store.Add(name));

        /// <summary>复制一条产线（立即保存）并加入草稿。复制的是<b>草稿</b>眼前这个样子。</summary>
        /// <returns>副本的草稿；源不存在时为 null。</returns>
        public LineInfo DuplicateLine(string id)
        {
            LineInfo src = Get(id);
            return src == null ? null : Adopt(_store.AddCopyOf(src));
        }

        /// <summary>删除一条产线（立即保存），并从草稿里去掉。</summary>
        public void DeleteLine(string id)
        {
            _store.Remove(id);
            _drafts.RemoveAll(l => string.Equals(l.Id, id, StringComparison.Ordinal));
            _baseline.Remove(id);
        }

        /// <summary>把一条产线收进草稿：深拷贝一份，记下原样。</summary>
        private LineInfo Adopt(LineInfo line)
        {
            LineInfo draft = LineConfigStore.Copy(line);
            _drafts.Add(draft);
            _baseline[draft.Id] = LineConfigStore.Json(line);
            return draft;
        }

        /// <summary>这条草稿与开始编辑时比有没有变化。</summary>
        private bool IsChanged(LineInfo draft) =>
            !_baseline.TryGetValue(draft.Id, out string b) || b != LineConfigStore.Json(draft);
    }
}
