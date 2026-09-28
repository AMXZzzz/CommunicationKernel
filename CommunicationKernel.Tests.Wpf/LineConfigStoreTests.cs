// -----------------------------------------------------------------------------
// 文件: LineConfigStoreTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住产线编排的存与取。
//
// 为什么值得测:
//   产线编排是现场一个工站一个点位配出来的，配一条线要十几分钟。它一旦丢了
//   或者串了，没有任何地方能把它推导回来——设备表里只有「有哪些设备」，
//   没有「它们怎么组成一条线」。
//
//   而这里最容易悄悄出错的是<b>复制产线</b>：副本必须换掉所有 Id，
//   工站上的参数绑定还得跟着指向新的参数 Id。少换一处不会抛异常，
//   表现是「改了副本，原线跟着变」或者「副本的参数一个都绑不上」，
//   都要等到现场下发时才发现。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;

using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class LineConfigStoreTests
{
    /// <summary>每个用例一份临时文件。并行执行，共用一份会互相覆盖。</summary>
    private static string TempFile() =>
        Path.Combine(Path.GetTempPath(), "ck-lines-" + Guid.NewGuid().ToString("N") + ".json");

    /// <summary>配一条有工站、有参数、参数已绑到工站上的线。</summary>
    private static LineInfo Sample(LineConfigStore store)
    {
        LineEditSession edit = store.BeginEdit();
        LineInfo line = edit.AddLine("SMT-16线");

        LineParam width = new LineParam { Name = "一轨宽度", Unit = "mm", Decimals = 1 };
        line.Params.Add(width);

        StationInfo st = new StationInfo { RouteId = "route-a" };
        st.Start.VariableId = "var-start";
        st.State.VariableId = "var-state";
        st.BindParam(width.Id, "var-width");
        line.Stations.Add(st);

        line.Alarms.Add(new AlarmRule { VariableId = "var-alarm", Title = "安全门" });

        edit.Save();
        return line;
    }

    // =========================================================================
    // 存下来，再读回来
    // =========================================================================

    /// <summary>配好的线必须能原样读回来——这是这个类存在的全部理由。</summary>
    [TestMethod]
    public void SavedLine_ComesBackIntact()
    {
        string file = TempFile();
        try
        {
            LineInfo saved = Sample(new LineConfigStore(null, file));

            // 换一个新实例，等同于重启程序
            LineConfigStore reopened = new LineConfigStore(null, file);
            LineInfo line = reopened.Get(saved.Id);

            Assert.IsNotNull(line, "重开之后产线不见了");
            Assert.AreEqual("SMT-16线", line.Name);
            Assert.HasCount(1, line.Stations);
            Assert.AreEqual("route-a", line.Stations[0].RouteId);
            Assert.AreEqual("var-start", line.Stations[0].Start.VariableId);
            Assert.HasCount(1, line.Params);
            Assert.AreEqual(1, line.Params[0].Decimals, "小数位没存住，回显会按 0 位显示");
            Assert.AreEqual("var-width", line.Stations[0].ParamVariableId(line.Params[0].Id));
        }
        finally { File.Delete(file); }
    }

    /// <summary>删掉的线不会在重启后复活。</summary>
    [TestMethod]
    public void RemovedLine_StaysRemoved()
    {
        string file = TempFile();
        try
        {
            LineConfigStore store = new LineConfigStore(null, file);
            LineInfo line = Sample(store);

            store.Remove(line.Id);

            Assert.IsNull(new LineConfigStore(null, file).Get(line.Id));
        }
        finally { File.Delete(file); }
    }

    // =========================================================================
    // 复制
    // =========================================================================

    /// <summary>
    /// 副本与原线必须完全分家：换掉所有 Id，且改一边不影响另一边。
    /// </summary>
    /// <remarks>
    /// 沿用旧 Id 的话，两条线会在按 Id 定位时互相串——删副本的一条报警规则，
    /// 原线上那条跟着没了。
    /// </remarks>
    [TestMethod]
    public void Duplicate_SharesNothingWithTheOriginal()
    {
        string file = TempFile();
        try
        {
            LineConfigStore store = new LineConfigStore(null, file);
            LineInfo src = Sample(store);

            LineInfo copy = store.AddCopyOf(src);

            Assert.IsNotNull(copy);
            Assert.AreNotEqual(src.Id, copy.Id, "产线 Id 没换");
            Assert.AreNotEqual(src.Params[0].Id, copy.Params[0].Id, "参数 Id 没换");
            Assert.AreNotEqual(src.Alarms[0].Id, copy.Alarms[0].Id, "报警规则 Id 没换");

            // 改副本不该动到原线
            copy.Stations[0].RouteId = "route-b";
            copy.Params[0].Name = "改过的名字";

            Assert.AreEqual("route-a", src.Stations[0].RouteId);
            Assert.AreEqual("一轨宽度", src.Params[0].Name);
        }
        finally { File.Delete(file); }
    }

    /// <summary>
    /// 副本里工站的参数绑定要指向<b>副本自己的</b>参数 Id。
    /// </summary>
    /// <remarks>
    /// 这一条最容易漏：参数 Id 换了、绑定还指着旧 Id，于是副本上每个参数都显示
    /// 「没有工站指定变量」，下发时一站都发不出去——而配置页看上去一切正常。
    /// </remarks>
    [TestMethod]
    public void Duplicate_RemapsParamBindingsToTheNewIds()
    {
        string file = TempFile();
        try
        {
            LineConfigStore store = new LineConfigStore(null, file);
            LineInfo src = Sample(store);

            LineInfo copy = store.AddCopyOf(src);

            string newParamId = copy.Params[0].Id;

            Assert.AreEqual(
                "var-width",
                copy.Stations[0].ParamVariableId(newParamId),
                "副本的参数绑定没跟着换 Id");

            // 旧 Id 在副本里必须查不到，否则说明绑定是照抄过来的
            Assert.AreEqual("", copy.Stations[0].ParamVariableId(src.Params[0].Id));
        }
        finally { File.Delete(file); }
    }

    // =========================================================================
    // 坏输入
    // =========================================================================

    /// <summary>
    /// 配置文件被写坏时以空配置起步，不抛异常，并且原文件<b>挪去存档、原样保留</b>。
    /// </summary>
    /// <remarks>
    /// 抛出去的话程序直接起不来；把坏文件删掉，就把唯一的排查线索也销毁了；
    /// 而把它留在原位，空配置的下一次保存（人发现产线没了，第一反应是再建一条）
    /// 就会把它整个盖掉。所以挪到 .bad-时间戳 存档，原位置留给新数据。
    /// </remarks>
    [TestMethod]
    public void BrokenFile_StartsEmptyAndKeepsTheFile()
    {
        string file = TempFile();
        try
        {
            File.WriteAllText(file, "{ 这不是 json");

            LineConfigStore store = new LineConfigStore(null, file);

            Assert.IsEmpty(store.GetAll());

            string[] kept = Directory.GetFiles(Path.GetDirectoryName(file)!, Path.GetFileName(file) + ".bad-*");
            Assert.HasCount(1, kept, "坏掉的配置文件没有另存，之后的保存会把它盖掉");
            Assert.AreEqual("{ 这不是 json", File.ReadAllText(kept[0]));
            foreach (string k in kept) File.Delete(k);
        }
        finally { File.Delete(file); }
    }

    /// <summary>
    /// 老配置里没有的集合字段，读回来必须是空集合而不是 null。
    /// </summary>
    /// <remarks>
    /// 加字段之前存下的配置反序列化后这些字段是 null，界面和计算处处要判空，
    /// 漏判一处就是一次 NullReference——而它只在「装了新版、读旧配置」时出现，
    /// 开发机上配置都是新的，测不出来。
    /// </remarks>
    [TestMethod]
    public void OldConfigWithoutNewFields_LoadsWithEmptyCollections()
    {
        string file = TempFile();
        try
        {
            // 只有 Id 和 Name，其余一概没有——模拟加字段之前存下的配置
            File.WriteAllText(file, "[{\"Id\":\"line-1\",\"Name\":\"老线\"}]");

            LineInfo line = new LineConfigStore(null, file).Get("line-1");

            Assert.IsNotNull(line);
            Assert.IsNotNull(line.Stations, "Stations 是 null");
            Assert.IsNotNull(line.Params, "Params 是 null");
            Assert.IsNotNull(line.Alarms, "Alarms 是 null");
            Assert.IsNotNull(line.Solo, "Solo 是 null");
            Assert.IsNotNull(line.State, "State 是 null");
            Assert.IsNotNull(line.StateMap, "StateMap 是 null");
            Assert.IsNotNull(line.Output, "Output 是 null");
            Assert.IsNotNull(line.Cycle, "Cycle 是 null");
        }
        finally { File.Delete(file); }
    }

    /// <summary>
    /// Id 为空的条目要补一个 Id 留下来，<b>不能</b>丢掉。
    /// </summary>
    /// <remarks>
    /// 一条线是现场一站一站配出来的。因为少个 Id 就整条扔掉，人只会看到
    /// 「配置丢了」，而那十几分钟白配。手工编辑过配置文件时确实会出现空 Id。
    /// </remarks>
    [TestMethod]
    public void EntryWithBlankId_GetsANewIdAndSurvives()
    {
        string file = TempFile();
        try
        {
            File.WriteAllText(file, "[{\"Id\":\"\",\"Name\":\"空 Id 的线\"},{\"Id\":\"ok\",\"Name\":\"好的\"}]");

            IReadOnlyList<LineInfo> all = new LineConfigStore(null, file).GetAll();

            Assert.HasCount(2, all, "空 Id 的那条被丢掉了");

            LineInfo repaired = all[0];
            Assert.AreEqual("空 Id 的线", repaired.Name);
            Assert.IsFalse(string.IsNullOrWhiteSpace(repaired.Id), "没给它补上 Id");
            Assert.AreNotEqual("ok", repaired.Id, "补出来的 Id 跟别人撞了");
        }
        finally { File.Delete(file); }
    }

    // =========================================================================
    // 变更通知
    // =========================================================================

    /// <summary>增删改都要发通知，否则监控页不会重建工艺流。</summary>
    [TestMethod]
    public void Changed_FiresOnEveryMutation()
    {
        string file = TempFile();
        try
        {
            LineConfigStore store = new LineConfigStore(null, file);

            int count = 0;
            store.Changed += () => count++;

            LineEditSession edit = store.BeginEdit();
            LineInfo line = edit.AddLine("线");
            Assert.AreEqual(1, count, "Add 没发通知");

            line.Name = "改过的名字";
            edit.Save();
            Assert.AreEqual(2, count, "保存编辑会话没发通知");

            store.UpdateLine(line.Id, l => l.Name = "又改了");
            Assert.AreEqual(3, count, "UpdateLine 没发通知");

            store.Remove(line.Id);
            Assert.AreEqual(4, count, "Remove 没发通知");
        }
        finally { File.Delete(file); }
    }

    /// <summary>订阅方抛异常不许掀翻存储——配置已经存下了，界面的问题是界面的。</summary>
    [TestMethod]
    public void SubscriberThrowing_DoesNotBreakTheStore()
    {
        string file = TempFile();
        try
        {
            LineConfigStore store = new LineConfigStore(null, file);
            store.Changed += () => throw new InvalidOperationException("界面炸了");

            LineEditSession edit = store.BeginEdit();
            LineInfo line = edit.AddLine("线");

            Assert.IsNotNull(store.Get(line.Id));
            Assert.HasCount(1, new LineConfigStore(null, file).GetAll(), "没能落盘");
        }
        finally { File.Delete(file); }
    }

    // =========================================================================
    // 草稿编辑与写时复制
    //
    // 产线配置页曾直接改存储里的对象，而 MES 监控与下发读的是同一批：
    // 没保存的点位在 MES 页按「启动」时就已经在用；下发的保持循环在后台线程遍历
    // 工站列表，界面线程同时在增删，会抛「集合已修改」。
    // =========================================================================

    [TestMethod]
    public void 草稿上的改动_保存之前_MES读到的配置不变()
    {
        string file = TempFile();
        try
        {
            LineConfigStore store = new LineConfigStore(null, file);
            string id = Sample(store).Id;
            LineEditSession edit = store.BeginEdit();

            edit.Get(id).Stations.Add(new StationInfo { RouteId = "route-b" });

            Assert.HasCount(1, store.Get(id).Stations, "没点保存的工站不能出现在 MES 读的那份里");
            Assert.IsTrue(edit.IsDirty);

            edit.Save();

            Assert.HasCount(2, store.Get(id).Stations);
            Assert.IsFalse(edit.IsDirty);
        }
        finally { File.Delete(file); }
    }

    [TestMethod]
    public void 已发布的对象不会被改_后台线程手里那份一直完整()
    {
        string file = TempFile();
        try
        {
            LineConfigStore store = new LineConfigStore(null, file);
            string id = Sample(store).Id;
            LineInfo heldByLoop = store.Get(id);

            LineEditSession edit = store.BeginEdit();
            edit.Get(id).Stations.Clear();
            edit.Save();
            store.UpsertSolo(id, "solo-x", new[] { "v1" });

            Assert.HasCount(1, heldByLoop.Stations, "正在遍历它的线程不能看到列表在脚下变化");
            Assert.IsEmpty(heldByLoop.Solo);
            Assert.AreNotSame(heldByLoop, store.Get(id));
        }
        finally { File.Delete(file); }
    }

    [TestMethod]
    public void MES页改了离散设备_配置页再保存同一条_报冲突不覆盖()
    {
        string file = TempFile();
        try
        {
            LineConfigStore store = new LineConfigStore(null, file);
            string id = Sample(store).Id;
            LineEditSession edit = store.BeginEdit();

            store.UpsertSolo(id, "solo-x", new[] { "v1", "", "v2" });
            edit.Get(id).Name = "改个名";
            LineCommitResult r = edit.Save();

            CollectionAssert.Contains(r.Conflicted.ToArray(), id);
            Assert.AreEqual("SMT-16线", store.Get(id).Name);
            CollectionAssert.AreEqual(new[] { "v1", "v2" }, store.Get(id).Solo.Single().FieldVariableIds, "空格位不存");
        }
        finally { File.Delete(file); }
    }

    [TestMethod]
    public void 只提交改过的_别处刚保存的那条不被旧副本盖掉()
    {
        string file = TempFile();
        try
        {
            LineConfigStore store = new LineConfigStore(null, file);
            string a = Sample(store).Id;
            string b = store.Add("二号线").Id;
            LineEditSession mine = store.BeginEdit();

            store.UpdateLine(b, l => l.Name = "二号线（别处改）");
            mine.Get(a).Name = "一号线（我改）";
            LineCommitResult r = mine.Save();

            Assert.IsFalse(r.HasProblems);
            Assert.AreEqual("二号线（别处改）", store.Get(b).Name, "我没碰过二号线，不能把它改回去");
            Assert.AreEqual("一号线（我改）", store.Get(a).Name);
        }
        finally { File.Delete(file); }
    }

    [TestMethod]
    public void 编辑期间被删掉的线_保存时报Gone_不复活()
    {
        string file = TempFile();
        try
        {
            LineConfigStore store = new LineConfigStore(null, file);
            string id = Sample(store).Id;
            LineEditSession edit = store.BeginEdit();

            store.Remove(id);
            edit.Get(id).Name = "改个名";

            CollectionAssert.Contains(edit.Save().Gone.ToArray(), id);
            Assert.IsNull(store.Get(id));
        }
        finally { File.Delete(file); }
    }

    [TestMethod]
    public void 重新载入时磁盘文件读坏了_内存里的产线不丢()
    {
        string file = TempFile();
        try
        {
            LineConfigStore store = new LineConfigStore(null, file);
            string id = Sample(store).Id;
            File.WriteAllText(file, "{ 手改写坏了");

            Assert.IsFalse(store.Reload());
            Assert.IsNotNull(store.Get(id), "读坏了就清空内存的话，下一次保存会把产线整个盖掉");

            foreach (string k in Directory.GetFiles(Path.GetDirectoryName(file)!, Path.GetFileName(file) + ".bad-*"))
                File.Delete(k);
        }
        finally { File.Delete(file); }
    }
}