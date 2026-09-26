#nullable disable

// -----------------------------------------------------------------------------
// 文件: LogPageViewModelTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住通讯日志页的筛选、暂停、缓冲上限与导出。
//
// 为什么值得测:
//   日志页是现场出事时第一个被打开的地方。它的错都不响：
//     · 缓冲满了挤掉最旧一条时删错了显示行 —— 人看到的列表凭空少一条，
//       恰好少的可能就是那条报错；
//     · 暂停连接收也停了 —— 恢复后中间那段永远看不到，
//       而人按暂停，往往正因为那一段正在出事；
//     · 导出导的是整个缓冲而不是筛选结果 —— 人筛出「只看报错」再导出，
//       拿到的是两千条 INFO 淹没着的那几条。
// -----------------------------------------------------------------------------

using System;
using System.Linq;

using CommunicationKernel.UI.Wpf.Services.Logging;
using CommunicationKernel.UI.Wpf.ViewModels;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class LogPageViewModelTests
{
    /// <summary>
    /// 新建一个日志器 + ViewModel；派发就地执行，免得测试里需要 WPF Application。
    /// </summary>
    private static (MemoryAppLogger Log, LogPageViewModel Vm) NewRig()
    {
        MemoryAppLogger log = new MemoryAppLogger();
        return (log, new LogPageViewModel(log, work => work()));
    }

    // ============================================================================
    // 接收与计数
    // ============================================================================

    [TestMethod]
    public void 新条目进列表_并按级别计数()
    {
        (MemoryAppLogger log, LogPageViewModel vm) = NewRig();

        log.Info("Host", "连上了");
        log.Warn("MES", "工站 3 超时");
        log.Error("PLC", "读失败", new InvalidOperationException("boom"));
        log.Debug("Poll", "tick");

        Assert.HasCount(4, vm.FilteredEntries);
        Assert.AreEqual(4, vm.AllCount);
        Assert.AreEqual(1, vm.InfoCount);
        Assert.AreEqual(1, vm.WarnCount);
        Assert.AreEqual(1, vm.ErrorCount);
        Assert.AreEqual(1, vm.DebugCount);
        CollectionAssert.AreEqual(
            new[] { "INF", "WRN", "ERR", "DBG" },
            vm.FilteredEntries.Select(e => e.LevelShort).ToArray());
    }

    [TestMethod]
    public void 构造时带上日志器里已有的历史条目()
    {
        MemoryAppLogger log = new MemoryAppLogger();
        log.Info("Boot", "启动");
        log.Warn("Boot", "配置缺一项");

        LogPageViewModel vm = new LogPageViewModel(log, work => work());

        Assert.HasCount(2, vm.FilteredEntries);
        CollectionAssert.Contains(vm.Categories, "Boot");
    }

    // ============================================================================
    // 筛选
    // ============================================================================

    [TestMethod]
    public void 级别_分类_关键字_三个条件同时生效()
    {
        (MemoryAppLogger log, LogPageViewModel vm) = NewRig();
        log.Warn("MES", "工站 3 超时");
        log.Warn("PLC", "工站 3 重连");
        log.Info("MES", "工站 3 启动");
        log.Warn("MES", "工站 4 超时");

        vm.FilterLevel = "WARN";
        vm.FilterCategory = "MES";
        vm.FilterText = "工站 3";

        Assert.HasCount(1, vm.FilteredEntries);
        Assert.AreEqual("工站 3 超时", vm.FilteredEntries[0].Message);
    }

    [TestMethod]
    public void 关键字不分大小写_分类也算命中()
    {
        (MemoryAppLogger log, LogPageViewModel vm) = NewRig();
        log.Info("Modbus", "frame ok");
        log.Info("Host", "TIMEOUT on read");

        vm.FilterText = "modbus";
        Assert.HasCount(1, vm.FilteredEntries);

        vm.FilterText = "timeout";
        Assert.HasCount(1, vm.FilteredEntries);
        Assert.AreEqual("Host", vm.FilteredEntries[0].Category);
    }

    [TestMethod]
    public void 筛选期间到达的新条目_不满足条件的不进列表()
    {
        (MemoryAppLogger log, LogPageViewModel vm) = NewRig();
        vm.FilterLevel = "ERROR";

        log.Info("Host", "普通");
        log.Error("Host", "坏了", null);

        Assert.HasCount(1, vm.FilteredEntries);
        Assert.AreEqual(2, vm.AllCount, "计数按缓冲算，不受筛选影响");
    }

    // ============================================================================
    // 暂停
    // ============================================================================

    [TestMethod]
    public void 暂停只停显示不停接收_恢复后中间那段补上()
    {
        (MemoryAppLogger log, LogPageViewModel vm) = NewRig();
        log.Info("Host", "暂停前");

        vm.Paused = true;
        log.Error("PLC", "暂停中出的事", null);

        Assert.HasCount(1, vm.FilteredEntries, "暂停中列表不动");
        Assert.AreEqual(2, vm.AllCount, "但缓冲照收");
        Assert.AreEqual("已暂停", vm.FollowText);

        vm.Paused = false;

        Assert.HasCount(2, vm.FilteredEntries);
        Assert.AreEqual("暂停中出的事", vm.FilteredEntries[1].Message);
    }

    // ============================================================================
    // 缓冲上限
    // ============================================================================

    [TestMethod]
    public void 缓冲满了挤掉最旧一条_显示列表跟着去掉它()
    {
        (MemoryAppLogger log, LogPageViewModel vm) = NewRig();

        for (int i = 0; i < LogPageViewModel.MaxEntries + 1; i++)
            log.Info("Host", "#" + i);

        Assert.AreEqual(LogPageViewModel.MaxEntries, vm.AllCount);
        Assert.HasCount(LogPageViewModel.MaxEntries, vm.FilteredEntries);
        Assert.AreEqual("#1", vm.FilteredEntries[0].Message);
    }

    [TestMethod]
    public void 被挤掉的那条早被筛掉时_不能误删显示列表的第一条()
    {
        (MemoryAppLogger log, LogPageViewModel vm) = NewRig();

        // 最旧的一条是 INFO，其余全是 ERROR；只看 ERROR
        log.Info("Host", "最旧的 INFO");
        for (int i = 0; i < LogPageViewModel.MaxEntries - 1; i++)
            log.Error("PLC", "E" + i, null);

        vm.FilterLevel = "ERROR";
        Assert.AreEqual("E0", vm.FilteredEntries[0].Message);

        // 再来一条：缓冲溢出，被挤掉的是那条 INFO——它本来就不在显示列表里
        log.Error("PLC", "新来的", null);

        Assert.AreEqual("E0", vm.FilteredEntries[0].Message, "E0 还在缓冲里，不能从显示里消失");
        Assert.AreEqual("新来的", vm.FilteredEntries[vm.FilteredEntries.Count - 1].Message);
        Assert.HasCount(LogPageViewModel.MaxEntries, vm.FilteredEntries);
    }

    // ============================================================================
    // 毫秒 / 导出 / 清空
    // ============================================================================

    [TestMethod]
    public void 毫秒开关改变已有条目的时刻格式()
    {
        (MemoryAppLogger log, LogPageViewModel vm) = NewRig();
        log.Info("Host", "x");

        Assert.HasCount(8, vm.FilteredEntries[0].Time.ToCharArray(), "HH:mm:ss");

        vm.ShowMillis = true;

        Assert.HasCount(12, vm.FilteredEntries[0].Time.ToCharArray(), "HH:mm:ss.fff");
    }

    [TestMethod]
    public void 导出的是筛选后的条目_制表符分隔()
    {
        (MemoryAppLogger log, LogPageViewModel vm) = NewRig();
        log.Info("Host", "普通");
        log.Error("PLC", "坏了", null);

        vm.FilterLevel = "ERROR";
        string[] lines = vm.ExportText().Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);

        Assert.HasCount(1, lines);
        string[] cols = lines[0].Split('\t');
        Assert.HasCount(4, cols);
        Assert.AreEqual("ERR", cols[1]);
        Assert.AreEqual("PLC", cols[2]);
        Assert.StartsWith("坏了", cols[3]);
    }

    [TestMethod]
    public void 清空连日志器一起清_分类回到只剩全部()
    {
        (MemoryAppLogger log, LogPageViewModel vm) = NewRig();
        log.Info("Host", "a");
        log.Warn("MES", "b");
        vm.FilterCategory = "MES";

        vm.ClearCommand.Execute(null);

        Assert.IsEmpty(vm.FilteredEntries);
        Assert.AreEqual(0, vm.AllCount);
        Assert.IsEmpty(log.GetRecent());
        CollectionAssert.AreEqual(new[] { LogPageViewModel.AllCategories }, vm.Categories.ToArray());
        Assert.AreEqual(LogPageViewModel.AllCategories, vm.FilterCategory);
    }
}
