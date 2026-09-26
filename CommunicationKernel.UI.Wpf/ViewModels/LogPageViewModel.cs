#nullable disable

// -----------------------------------------------------------------------------
// 文件: ViewModels/LogPageViewModel.cs
// 层级: UI 层 — WPF 日志页 ViewModel
// 作用: 订阅 IAppLogger.EntryAdded，把日志转成可绑定项；
//       支持级别 / 分类 / 关键字筛选、暂停、毫秒显示、导出与清空。
// 调用链:
//   IAppLogger（任意服务层）→ EntryAdded
//     → LogPageViewModel.OnEntryAdded → FilteredEntries → 列表
//
// 与 Web 端的关系：
//   对应 CommunicationKernel.UI.WebMaster/Components/Pages/LogPage.razor：
//   级别分段（带计数）、分类下拉、搜索框、自动滚动 / 毫秒 / 暂停、
//   底部「显示 N · 缓冲 N / 2000」。
//
//   此前这一页的列表模板绑的是 TimeText / LevelText / Source，
//   而条目上的属性叫 Time / Level / Category——三个名字全对不上，
//   WPF 的绑定失败是静默的，于是时间、级别、分类三列一直是空的，
//   只剩一列正文挤在右半边。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Windows;
using CommunicationKernel.UI.Wpf.Services.Logging;

namespace CommunicationKernel.UI.Wpf.ViewModels
{
    // ============================================================================
    // 单条日志
    // ============================================================================

    /// <summary>日志列表中的一行。</summary>
    public sealed class LogEntryItemViewModel
    {
        /// <summary>日志产生时刻。</summary>
        public DateTime Timestamp { get; set; }

        /// <summary>显示用时刻；是否带毫秒由页面上的开关决定。</summary>
        public string Time { get; set; }

        /// <summary>日志级别："INFO"、"WARN"、"ERROR"、"DEBUG"。</summary>
        public string Level { get; set; }

        /// <summary>
        /// 级别的三字母短标：INF / WRN / ERR / DBG。
        /// </summary>
        /// <remarks>与 Web 一致。定宽三个字母，级别那一列才对得齐。</remarks>
        public string LevelShort
        {
            get
            {
                switch (Level)
                {
                    case "ERROR": return "ERR";
                    case "WARN": return "WRN";
                    case "DEBUG": return "DBG";
                    default: return "INF";
                }
            }
        }

        /// <summary>日志分类（产生日志的模块）。</summary>
        public string Category { get; set; }

        /// <summary>正文。</summary>
        public string Message { get; set; }
    }

    // ============================================================================
    // 日志页 ViewModel
    // ============================================================================

    /// <summary>通讯日志页的 ViewModel。</summary>
    public sealed class LogPageViewModel : ViewModelBase
    {
        // ============================================================================
        // 常量与字段
        // ============================================================================

        /// <summary>缓冲上限，超出时丢掉最旧的条目。与 Web 端同为 2000。</summary>
        public const int MaxEntries = 2000;

        /// <summary>分类下拉里「不筛选」那一项的文字。</summary>
        public const string AllCategories = "全部分类";

        /// <summary>应用日志记录器。</summary>
        private readonly IAppLogger _logger;

        /// <summary>把工作排到 UI 线程的方式；见构造函数。</summary>
        private readonly Action<Action> _post;

        /// <summary>全部已接收的条目，筛选条件变化时从这里重建显示列表。</summary>
        private readonly List<LogEntryItemViewModel> _all = new List<LogEntryItemViewModel>();

        /// <summary><see cref="FilterLevel"/> 的后备字段。</summary>
        private string _filterLevel = "ALL";

        /// <summary><see cref="FilterText"/> 的后备字段。</summary>
        private string _filterText = string.Empty;

        /// <summary><see cref="FilterCategory"/> 的后备字段。</summary>
        private string _filterCategory = AllCategories;

        /// <summary><see cref="AutoScroll"/> 的后备字段。</summary>
        private bool _autoScroll = true;

        /// <summary><see cref="ShowMillis"/> 的后备字段。</summary>
        private bool _showMillis;

        /// <summary><see cref="Paused"/> 的后备字段。</summary>
        private bool _paused;

        // ============================================================================
        // 公开属性
        // ============================================================================

        /// <summary>筛选后的条目，列表绑定这里。</summary>
        public ObservableCollection<LogEntryItemViewModel> FilteredEntries { get; }
            = new ObservableCollection<LogEntryItemViewModel>();

        /// <summary>分类下拉的可选项：「全部分类」+ 已出现过的分类。</summary>
        public ObservableCollection<string> Categories { get; }
            = new ObservableCollection<string> { AllCategories };

        /// <summary>级别筛选："ALL"、"INFO"、"WARN"、"ERROR"、"DEBUG"。</summary>
        public string FilterLevel
        {
            get => _filterLevel;
            set { if (SetProperty(ref _filterLevel, value ?? "ALL")) ApplyFilter(); }
        }

        /// <summary>关键字筛选，不区分大小写，匹配正文与分类。</summary>
        public string FilterText
        {
            get => _filterText;
            set { if (SetProperty(ref _filterText, value ?? string.Empty)) ApplyFilter(); }
        }

        /// <summary>分类筛选；<see cref="AllCategories"/> 表示不筛。</summary>
        public string FilterCategory
        {
            get => _filterCategory;
            set { if (SetProperty(ref _filterCategory, value ?? AllCategories)) ApplyFilter(); }
        }

        /// <summary>是否自动滚到最新一条。</summary>
        public bool AutoScroll
        {
            get => _autoScroll;
            set { if (SetProperty(ref _autoScroll, value)) OnPropertyChanged(nameof(FollowText)); }
        }

        /// <summary>
        /// 时刻是否显示到毫秒。
        /// </summary>
        /// <remarks>
        /// 默认不显示：一屏里全是 .123 .456 很难扫。但排查「两帧挨得多近」时
        /// 秒级精度不够用——同一秒里的十几条看不出先后间隔。
        /// </remarks>
        public bool ShowMillis
        {
            get => _showMillis;
            set
            {
                if (!SetProperty(ref _showMillis, value)) return;

                foreach (LogEntryItemViewModel e in _all)
                    e.Time = FormatTime(e.Timestamp);

                ApplyFilter();
            }
        }

        /// <summary>
        /// 是否暂停刷新列表。
        /// </summary>
        /// <remarks>
        /// 暂停只停<b>显示</b>，不停接收：新条目照样进缓冲，计数照样涨。
        /// 停接收的话，恢复之后中间那一段就永远看不到了——而人按暂停，
        /// 往往正是因为那一段正在出事。
        /// </remarks>
        public bool Paused
        {
            get => _paused;
            set
            {
                if (!SetProperty(ref _paused, value)) return;

                OnPropertyChanged(nameof(FollowText));
                if (!value) ApplyFilter();
            }
        }

        /// <summary>底部右侧的状态字。</summary>
        public string FollowText => Paused ? "已暂停" : AutoScroll ? "跟随中" : "未跟随";

        /// <summary>缓冲里的总条数。</summary>
        public int AllCount => _all.Count;

        /// <summary>INFO 条数。</summary>
        public int InfoCount => _all.Count(e => e.Level == "INFO");

        /// <summary>WARN 条数。</summary>
        public int WarnCount => _all.Count(e => e.Level == "WARN");

        /// <summary>ERROR 条数。</summary>
        public int ErrorCount => _all.Count(e => e.Level == "ERROR");

        /// <summary>DEBUG 条数。</summary>
        public int DebugCount => _all.Count(e => e.Level == "DEBUG");

        /// <summary>底部左侧：「显示 N · 缓冲 N / 2000」。</summary>
        public string BufferText =>
            "显示 " + FilteredEntries.Count + " · 缓冲 " + _all.Count + " / " + MaxEntries;

        /// <summary>缓冲占用比例 0~1，底部那根细条的长度。</summary>
        public double BufferRatio => (double)_all.Count / MaxEntries;

        /// <summary>列表顶上那行日期，形如「2026-09-21 星期一」。</summary>
        public string DateText
        {
            get
            {
                DateTime d = _all.Count > 0 ? _all[_all.Count - 1].Timestamp : DateTime.Now;
                string[] week = { "星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六" };
                return d.ToString("yyyy-MM-dd") + " " + week[(int)d.DayOfWeek];
            }
        }

        // ============================================================================
        // 命令
        // ============================================================================

        /// <summary>清空全部日志。</summary>
        public RelayCommand ClearCommand { get; }

        // ============================================================================
        // 构造函数
        // ============================================================================

        /// <param name="logger">应用日志记录器，必须非 null。</param>
        public LogPageViewModel(IAppLogger logger)
            : this(logger, PostToUi)
        {
        }

        /// <param name="logger">应用日志记录器，必须非 null。</param>
        /// <param name="post">
        /// 把一段工作排到 UI 线程上执行。日志可能从任意线程写入，而列表只能在 UI 线程改。
        /// 单元测试里没有 WPF Application，传 <c>a =&gt; a()</c> 就地执行即可。
        /// </param>
        public LogPageViewModel(IAppLogger logger, Action<Action> post)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _post = post ?? throw new ArgumentNullException(nameof(post));
            _logger.EntryAdded += OnEntryAdded;

            ClearCommand = new RelayCommand(ExecuteClear);

            // 载入已有的历史条目（启动阶段服务层可能已经写过日志）
            foreach (LogEntry entry in _logger.GetRecent())
                Accept(Convert(entry));

            ApplyFilter();
        }

        // ============================================================================
        // 导出
        // ============================================================================

        /// <summary>
        /// 把当前<b>显示中</b>的条目拼成纯文本。
        /// </summary>
        /// <returns>一行一条：时刻、级别、分类、正文，以制表符分隔。</returns>
        /// <remarks>
        /// 导出的是筛选后的结果，不是整个缓冲——人筛出「只看报错」再导出，
        /// 要的就是那几条，而不是被两千条 INFO 淹没的那几条。
        /// </remarks>
        public string ExportText()
        {
            StringBuilder sb = new StringBuilder();

            foreach (LogEntryItemViewModel e in FilteredEntries)
            {
                sb.Append(e.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append('\t')
                  .Append(e.LevelShort).Append('\t')
                  .Append(e.Category).Append('\t')
                  .Append(e.Message).AppendLine();
            }

            return sb.ToString();
        }

        // ============================================================================
        // 接收
        // ============================================================================

        /// <summary>
        /// 新日志到达。可能在任意线程调用，内部切回 UI 线程。
        /// </summary>
        /// <param name="entry">新条目。</param>
        private void OnEntryAdded(LogEntry entry)
        {
            LogEntryItemViewModel vm = Convert(entry);

            _post(() =>
            {
                LogEntryItemViewModel dropped = Accept(vm);

                if (!Paused)
                {
                    // 被挤掉的是缓冲里最旧的一条。它若正显示着，必然在显示列表最前面
                    // （两边同序）；它若早被筛掉了，就不能删显示列表的第一条——那是另一条
                    if (dropped != null && FilteredEntries.Count > 0 && ReferenceEquals(FilteredEntries[0], dropped))
                        FilteredEntries.RemoveAt(0);

                    if (Matches(vm))
                        FilteredEntries.Add(vm);
                }

                RaiseCounts();
            });
        }

        /// <summary>
        /// 默认的派发方式：排到 WPF 的 UI 线程。
        /// </summary>
        /// <param name="work">要在 UI 线程执行的工作。</param>
        /// <remarks>
        /// 应用正在退出（Application.Current 已为 null）时丢弃——此时已无界面可更新，
        /// 而日志器那头照样收着，不会丢。
        /// </remarks>
        private static void PostToUi(Action work)
        {
            Application app = Application.Current;
            if (app == null) return;

            app.Dispatcher.InvokeAsync(work);
        }

        /// <summary>
        /// 收进缓冲，登记分类。
        /// </summary>
        /// <param name="vm">新条目。</param>
        /// <returns>因超出上限被丢掉的最旧一条；没丢则为 null。</returns>
        private LogEntryItemViewModel Accept(LogEntryItemViewModel vm)
        {
            _all.Add(vm);

            if (!string.IsNullOrEmpty(vm.Category) && !Categories.Contains(vm.Category))
                Categories.Add(vm.Category);

            if (_all.Count <= MaxEntries) return null;

            LogEntryItemViewModel oldest = _all[0];
            _all.RemoveAt(0);
            return oldest;
        }

        /// <summary>把核心模型转成列表行。</summary>
        /// <param name="entry">日志条目。</param>
        /// <returns>列表行。</returns>
        private LogEntryItemViewModel Convert(LogEntry entry) => new LogEntryItemViewModel
        {
            Timestamp = entry.Timestamp,
            Time = FormatTime(entry.Timestamp),
            Level = entry.Level,
            Category = entry.Category ?? string.Empty,
            Message = entry.Message ?? string.Empty,
        };

        /// <summary>按毫秒开关格式化时刻。</summary>
        /// <param name="t">时刻。</param>
        /// <returns>显示用文字。</returns>
        private string FormatTime(DateTime t) => t.ToString(_showMillis ? "HH:mm:ss.fff" : "HH:mm:ss");

        /// <summary>一条日志是否满足当前筛选。</summary>
        /// <param name="vm">日志行。</param>
        /// <returns>满足则为真。</returns>
        private bool Matches(LogEntryItemViewModel vm)
        {
            if (_filterLevel != "ALL" && vm.Level != _filterLevel)
                return false;

            if (_filterCategory != AllCategories && !string.Equals(vm.Category, _filterCategory, StringComparison.Ordinal))
                return false;

            if (!string.IsNullOrWhiteSpace(_filterText))
            {
                bool hit =
                    vm.Message.IndexOf(_filterText, StringComparison.OrdinalIgnoreCase) >= 0
                    || vm.Category.IndexOf(_filterText, StringComparison.OrdinalIgnoreCase) >= 0;

                if (!hit) return false;
            }

            return true;
        }

        /// <summary>从缓冲重建显示列表。</summary>
        private void ApplyFilter()
        {
            FilteredEntries.Clear();

            foreach (LogEntryItemViewModel vm in _all)
            {
                if (Matches(vm))
                    FilteredEntries.Add(vm);
            }

            RaiseCounts();
        }

        /// <summary>通知计数类属性。</summary>
        private void RaiseCounts()
        {
            OnPropertyChanged(nameof(AllCount));
            OnPropertyChanged(nameof(InfoCount));
            OnPropertyChanged(nameof(WarnCount));
            OnPropertyChanged(nameof(ErrorCount));
            OnPropertyChanged(nameof(DebugCount));
            OnPropertyChanged(nameof(BufferText));
            OnPropertyChanged(nameof(BufferRatio));
            OnPropertyChanged(nameof(DateText));
        }

        /// <summary>清空日志器缓冲与本页列表。</summary>
        private void ExecuteClear()
        {
            _logger.Clear();
            _all.Clear();
            FilteredEntries.Clear();

            while (Categories.Count > 1)
                Categories.RemoveAt(Categories.Count - 1);

            FilterCategory = AllCategories;
            RaiseCounts();
        }
    }
}
