// -----------------------------------------------------------------------------
// 文件: RouteAutoConnectTrackerTests.cs
// 层级: 测试 — WebMaster
// 作用: 钉住后台自动连接的两条规则——人手动断开的不许自动连，连不上的按节奏退避。
//
// 为什么值得测：
//   Web 端的自动连接全靠这一个类。规则一旦走样，出的问题都是静默的：
//     · 保持失效 —— 人点了「断开」，几秒后设备自己连回去，检修时串口松不开；
//     · 退避失效 —— 一台拔了网线的设备让每个节拍都卡在 TCP 超时上；
//     · 退避不封顶 —— 整天关着的设备几小时才试一次，上电之后迟迟接不上；
//     · 删掉的设备不忘 —— 同 ID 再导入后永远不自动连，界面上看不出原因。
// -----------------------------------------------------------------------------

using System;
using CommunicationKernel.UI.WebMaster.Services;

namespace CommunicationKernel.Tests.WebMaster;

// 自动连接记账：手动断开的保持、连不上的退避
[TestClass]
public class RouteAutoConnectTrackerTests {

    /// <summary>可拨动的假时钟。</summary>
    private sealed class Clock {
        public DateTime Now { get; set; } = new DateTime(2026, 9, 24, 8, 0, 0, DateTimeKind.Utc);
        public void Advance(double seconds) => Now = Now.AddSeconds(seconds);
    }

    // 头一回见它不在线，立刻就该去连
    [TestMethod]
    public void UnknownRoute_IsDueImmediately() {
        var tracker = new RouteAutoConnectTracker();

        Assert.IsTrue(tracker.IsDue("plc-1"));
        Assert.IsFalse(tracker.IsHeld("plc-1"));
    }

    [TestMethod]
    public void CardShowsCurrentAttemptAndRetryTimeUntilPauseOrRecovery() {
        var clock = new Clock();
        var tracker = new RouteAutoConnectTracker(() => clock.Now);
        tracker.NoteFailure("A", "超时");
        clock.Advance(10);
        tracker.NoteFailure("A", "连接被拒绝");
        Assert.AreEqual(new ConnectionFailure("连接被拒绝", clock.Now, clock.Now.AddSeconds(20)), tracker.GetFailure("a"));
        tracker.Hold("A");
        Assert.IsNull(tracker.GetFailure("a"));
        tracker.Resume("A");
        tracker.NoteFailure("A", "超时");
        tracker.NoteSuccess("A");
        Assert.IsNull(tracker.GetFailure("A"));
    }

    // 退避 10 → 20 → 40 → 60 秒，之后一直 60 秒封顶
    [TestMethod]
    public void Failures_BackOff_10_20_40_ThenCapAt60() {
        var clock = new Clock();
        var tracker = new RouteAutoConnectTracker(() => clock.Now);

        foreach (int expected in new[] { 10, 20, 40, 60, 60, 60 }) {
            tracker.NoteFailure("plc-1");

            clock.Advance(expected - 1);
            Assert.IsFalse(tracker.IsDue("plc-1"), "退避 " + expected + " 秒，提前一秒不该再试");

            clock.Advance(1);
            Assert.IsTrue(tracker.IsDue("plc-1"), "退避 " + expected + " 秒，到点就该再试");
        }
    }

    // 连上之后退避清零：下次掉线从最短间隔重新开始，并报出之前失败了几次
    [TestMethod]
    public void Success_ResetsBackoff_AndReportsPriorFailures() {
        var clock = new Clock();
        var tracker = new RouteAutoConnectTracker(() => clock.Now);

        tracker.NoteFailure("plc-1");
        tracker.NoteFailure("plc-1");
        tracker.NoteFailure("plc-1");

        Assert.AreEqual(3, tracker.NoteSuccess("plc-1"), "日志里要写「自动重试第 4 次」");
        Assert.IsTrue(tracker.IsDue("plc-1"));

        Assert.AreEqual(1, tracker.NoteFailure("plc-1"), "重新从第 1 次数起");
        clock.Advance(10);
        Assert.IsTrue(tracker.IsDue("plc-1"), "重新从 10 秒起退避，而不是接着 60 秒");
    }

    // 人点了「断开」：退避到没到点都不许连，直到人点「连接」
    [TestMethod]
    public void Held_IsNeverDue_UntilResumed() {
        var clock = new Clock();
        var tracker = new RouteAutoConnectTracker(() => clock.Now);

        tracker.Hold("plc-1");
        Assert.IsTrue(tracker.IsHeld("plc-1"));
        Assert.IsFalse(tracker.IsDue("plc-1"));

        clock.Advance(3600);
        Assert.IsFalse(tracker.IsDue("plc-1"), "手动断开的设备过多久都不许自己连回去");

        tracker.Resume("plc-1");
        Assert.IsFalse(tracker.IsHeld("plc-1"));
        Assert.IsTrue(tracker.IsDue("plc-1"), "点了「连接」之后立刻可试");
    }

    // 「连接」同时清掉退避：人点了连接，不该再等上一轮失败留下的 60 秒
    [TestMethod]
    public void Resume_ClearsBackoff() {
        var tracker = new RouteAutoConnectTracker(() => new DateTime(2026, 9, 24, 8, 0, 0, DateTimeKind.Utc));

        for (int i = 0; i < 5; i++) tracker.NoteFailure("plc-1");
        Assert.IsFalse(tracker.IsDue("plc-1"));

        tracker.Resume("plc-1");
        Assert.IsTrue(tracker.IsDue("plc-1"));
    }

    // 改了参数：退避作废，但手动断开的保持不动——改参数不等于要连
    [TestMethod]
    public void ResetBackoff_KeepsHold() {
        var tracker = new RouteAutoConnectTracker(() => new DateTime(2026, 9, 24, 8, 0, 0, DateTimeKind.Utc));

        tracker.NoteFailure("a");
        tracker.ResetBackoff("a");
        Assert.IsTrue(tracker.IsDue("a"), "改好 IP 之后下一拍就按新参数试");

        tracker.Hold("b");
        tracker.ResetBackoff("b");
        Assert.IsTrue(tracker.IsHeld("b"));
        Assert.IsFalse(tracker.IsDue("b"));
    }

    // 删除没做成时撤回保持，只撤保持，不碰别的
    [TestMethod]
    public void Unhold_OnlyLiftsHold() {
        var tracker = new RouteAutoConnectTracker();

        tracker.Hold("plc-1");
        tracker.Unhold("plc-1");

        Assert.IsFalse(tracker.IsHeld("plc-1"));
        Assert.IsTrue(tracker.IsDue("plc-1"));
    }

    // 「一键连接」：全部保持解除、全部退避清空
    [TestMethod]
    public void ResumeAll_LiftsEveryHoldAndBackoff() {
        var tracker = new RouteAutoConnectTracker(() => new DateTime(2026, 9, 24, 8, 0, 0, DateTimeKind.Utc));

        tracker.Hold("a");
        tracker.Hold("b");
        tracker.NoteFailure("c");

        tracker.ResumeAll();

        Assert.IsTrue(tracker.IsDue("a"));
        Assert.IsTrue(tracker.IsDue("b"));
        Assert.IsTrue(tracker.IsDue("c"));
    }

    // 配置里没有了的设备，保持与退避都忘掉；还在的原样保留
    [TestMethod]
    public void Prune_ForgetsRoutesNoLongerConfigured() {
        var tracker = new RouteAutoConnectTracker(() => new DateTime(2026, 9, 24, 8, 0, 0, DateTimeKind.Utc));

        tracker.Hold("deleted");
        tracker.NoteFailure("deleted-too");
        tracker.Hold("kept");
        tracker.NoteFailure("kept-too");

        tracker.Prune(new[] { "kept", "kept-too" });

        Assert.IsFalse(tracker.IsHeld("deleted"), "同一个 ID 将来再导入，不能被当成手动断开过");
        Assert.IsTrue(tracker.IsDue("deleted-too"));
        Assert.IsTrue(tracker.IsHeld("kept"));
        Assert.IsFalse(tracker.IsDue("kept-too"));
    }

    // 删除设备：保持与退避一并忘掉
    [TestMethod]
    public void Forget_ClearsHoldAndBackoff() {
        var tracker = new RouteAutoConnectTracker(() => new DateTime(2026, 9, 24, 8, 0, 0, DateTimeKind.Utc));

        tracker.Hold("plc-1");
        tracker.Forget("plc-1");
        Assert.IsTrue(tracker.IsDue("plc-1"));
    }

    // 路由 ID 不区分大小写：宿主返回的与本地配置里的写法可能不一致
    [TestMethod]
    public void RouteIds_AreCaseInsensitive() {
        var tracker = new RouteAutoConnectTracker();

        tracker.Hold("PLC-1");

        Assert.IsTrue(tracker.IsHeld("plc-1"));
        Assert.IsFalse(tracker.IsDue("Plc-1"));
    }

    // 空 ID 一律不是「该连」也不是「被保持」，写操作静默忽略
    [TestMethod]
    public void BlankRouteId_IsIgnored() {
        var tracker = new RouteAutoConnectTracker();

        tracker.Hold("");
        tracker.Hold(" ");

        Assert.IsFalse(tracker.IsDue(""));
        Assert.IsFalse(tracker.IsHeld(" "));
        Assert.AreEqual(0, tracker.NoteFailure(""));
    }

    // 日志只记第 1 次与之后每 10 次
    [TestMethod]
    public void ShouldLog_FirstAndEveryTenth() {
        Assert.IsTrue(RouteAutoConnectTracker.ShouldLog(1));
        Assert.IsFalse(RouteAutoConnectTracker.ShouldLog(2));
        Assert.IsFalse(RouteAutoConnectTracker.ShouldLog(9));
        Assert.IsTrue(RouteAutoConnectTracker.ShouldLog(10));
        Assert.IsFalse(RouteAutoConnectTracker.ShouldLog(11));
        Assert.IsTrue(RouteAutoConnectTracker.ShouldLog(20));
        Assert.IsFalse(RouteAutoConnectTracker.ShouldLog(0));
    }
}
