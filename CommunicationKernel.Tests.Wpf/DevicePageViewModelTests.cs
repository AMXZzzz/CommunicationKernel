#nullable disable

// -----------------------------------------------------------------------------
// 文件: DevicePageViewModelTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住设备页的汇总计数、一键连接 / 断开的可用性，以及删设备时变量的去留。
//
// 为什么值得测:
//   删设备时变量的处理有两个方向的损失：
//     · 设备删了、变量没删 —— 变量留在一条不存在的路由名下，变量页多出一个残留设备；
//     · 设备没删成（引擎注销失败）、变量却先删了 —— 人看到「删除失败」，
//       回头发现变量凭空少了一批，而地址是现场一条条填的。
//   所以变量必须等设备<b>真的</b>从列表里消失才删，且只在人勾选了之后。
//
//   汇总计数把「未连接」和「异常」分开：前者点一下连接就好，后者要去查线路。
//   数错了，人就会在错误的方向上排查。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.ViewModels;
using CommunicationKernel.UI.Wpf.Views.Pages.Device;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class DevicePageViewModelTests
{
    // ============================================================================
    // 假件
    // ============================================================================

    /// <summary>内存里的设备服务：删除成败可控，事件同步发出。</summary>
    private sealed class FakeDevices : IDeviceService
    {
        public List<DeviceInfo> Items { get; } = new List<DeviceInfo>();
        public List<string> Connected { get; } = new List<string>();
        public List<string> Disconnected { get; } = new List<string>();
        public bool RemoveSucceeds { get; set; } = true;

        public event Action<string> OperationFailed;
        public event Action<IReadOnlyList<DeviceListItem>> DevicesChanged { add { } remove { } }
        public event Action<DeviceListItem> DeviceUpserted { add { } remove { } }
        public event Action<string> DeviceRemoved;
        public event Action<DeviceStatusUpdate> DeviceStatusChanged;

        /// <summary>模拟服务发一条状态更新。</summary>
        public void RaiseStatus(DeviceStatusUpdate update) => DeviceStatusChanged?.Invoke(update);

        public IReadOnlyList<DeviceListItem> Snapshot() =>
            Items.Select(d => new DeviceListItem { Device = d }).ToList();

        public void Load() { }
        public void Add(DeviceInfo info) => Items.Add(info);
        public void Update(DeviceInfo info) { }

        public void Remove(string id)
        {
            // 与真实服务一致：引擎注销失败就不删本地，只报错
            if (!RemoveSucceeds) {
                OperationFailed?.Invoke("删除设备失败：引擎不可用");
                return;
            }

            Items.RemoveAll(d => d.Id == id);
            DeviceRemoved?.Invoke(id);
        }

        public Task ConnectAsync(string id, CancellationToken ct)
        {
            Connected.Add(id);
            return Task.CompletedTask;
        }

        public void Disconnect(string id) => Disconnected.Add(id);
    }

    /// <summary>只存在内存里的变量表。</summary>
    private sealed class FakeVars : IVariableService
    {
        public List<VariableItem> Items { get; } = new List<VariableItem>();

        public event Action VariablesChanged { add { } remove { } }
        public IReadOnlyList<VariableItem> Variables => Items.ToArray();
        public void Add(VariableItem item) => Items.Add(item);
        public void Update(VariableItem item) { }
        public void Remove(string id) => Items.RemoveAll(v => v.Id == id);
        public Task<HostingOperationResult> WriteAsync(string id, object value, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    /// <summary>一套现建现用的设备页。</summary>
    private sealed class Rig
    {
        public FakeDevices Devices { get; } = new FakeDevices();
        public FakeVars Vars { get; } = new FakeVars();
        public DevicePageViewModel Vm { get; }
        public List<RemoveDeviceAsk> Asked { get; } = new List<RemoveDeviceAsk>();
        public (bool Ok, bool AlsoVars) Answer { get; set; } = (true, true);
        public List<string> Errors { get; } = new List<string>();

        public Rig(params (string Id, DeviceStatusType Status)[] devices)
            : this(devices.Select(d => new DeviceInfo {
                Id = d.Id, Name = "设备" + d.Id, Protocol = "modbus-tcp",
                StatusType = d.Status, IsConnected = d.Status == DeviceStatusType.Success,
            }).ToArray())
        {
        }

        /// <summary>以给定的几台设备开局（要带连接参数时用）。</summary>
        public static Rig Seeded(params DeviceInfo[] devices) => new Rig(devices);

        private Rig(DeviceInfo[] devices)
        {
            Devices.Items.AddRange(devices);

            DeviceListModel list = new DeviceListModel(Devices, work => work());
            Vm = new DevicePageViewModel(Devices, list, Vars);
            Vm.ConfirmRemove = ask => { Asked.Add(ask); return Answer; };
            Vm.RequestShowError += Errors.Add;
        }

        public void SeedVars(string routeId, int n)
        {
            for (int i = 0; i < n; i++)
                Vars.Add(new VariableItem { Id = Guid.NewGuid().ToString("N"), Name = routeId + "-" + i, DeviceId = routeId });
        }

        public DeviceInfo Dev(string id) => Devices.Items.First(d => d.Id == id);
    }

    // ============================================================================
    // 汇总
    // ============================================================================

    [TestMethod]
    public void 汇总把在线_异常_未连接分开数()
    {
        Rig rig = new Rig(
            ("a", DeviceStatusType.Success),
            ("b", DeviceStatusType.Error),
            ("c", DeviceStatusType.Offline),
            ("d", DeviceStatusType.Offline),
            ("e", DeviceStatusType.Connecting));

        Assert.AreEqual(5, rig.Vm.DeviceCount);
        Assert.AreEqual(1, rig.Vm.OnlineCount);
        Assert.AreEqual(1, rig.Vm.FaultCount);
        Assert.AreEqual(2, rig.Vm.PendingCount);
        Assert.AreEqual(1, rig.Vm.ConnectingCount);
    }

    [TestMethod]
    public void 设备状态变化时_汇总跟着变()
    {
        Rig rig = new Rig(("a", DeviceStatusType.Offline));
        List<string> raised = new List<string>();
        rig.Vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        rig.Dev("a").StatusType = DeviceStatusType.Success;

        Assert.AreEqual(1, rig.Vm.OnlineCount);
        Assert.AreEqual(0, rig.Vm.PendingCount);
        CollectionAssert.Contains(raised, nameof(DevicePageViewModel.OnlineCount));
    }

    [TestMethod]
    public void 展示列表末尾固定一张添加卡()
    {
        Rig rig = new Rig(("a", DeviceStatusType.Offline), ("b", DeviceStatusType.Offline));

        Assert.HasCount(3, rig.Vm.DisplayList);
        Assert.AreSame(AddDeviceMarker.Instance, rig.Vm.DisplayList[2]);
        Assert.IsFalse(rig.Vm.IsEmpty);

        Assert.IsTrue(new Rig().Vm.IsEmpty);
    }

    // ============================================================================
    // 一键连接 / 断开
    // ============================================================================

    [TestMethod]
    public void 全部在线时_一键连接不可用_离线设备也能暂停()
    {
        Rig allOn = new Rig(("a", DeviceStatusType.Success));
        Assert.IsFalse(allOn.Vm.ConnectAllCommand.CanExecute(null));
        Assert.IsTrue(allOn.Vm.DisconnectAllCommand.CanExecute(null));

        Rig allOff = new Rig(("a", DeviceStatusType.Offline));
        Assert.IsTrue(allOff.Vm.ConnectAllCommand.CanExecute(null));
        Assert.IsTrue(allOff.Vm.DisconnectAllCommand.CanExecute(null), "离线设备也会后台重试，所以需要能暂停");
    }

    [TestMethod]
    public void 一键连接只连没通的()
    {
        Rig rig = new Rig(
            ("on", DeviceStatusType.Success),
            ("off", DeviceStatusType.Offline),
            ("bad", DeviceStatusType.Error));

        rig.Vm.ConnectAllCommand.Execute(null);
        CollectionAssert.AreEquivalent(new[] { "off", "bad" }, rig.Devices.Connected);
    }

    [TestMethod]
    public void 一键断开_没连上的也一并断开_免得被后台自动连回去()
    {
        // 一键断开是为了让上位机松开全部串口。只断通着的那台的话，
        // 「off」「bad」还在后台重试，一上电就会被自动连接抢回去
        Rig rig = new Rig(
            ("on", DeviceStatusType.Success),
            ("off", DeviceStatusType.Offline),
            ("bad", DeviceStatusType.Error));

        rig.Vm.DisconnectAllCommand.Execute(null);
        CollectionAssert.AreEquivalent(new[] { "on", "off", "bad" }, rig.Devices.Disconnected);
    }

    [TestMethod]
    public void 手动断开标记_只随连接断开动作改变_状态流更新不抹掉它()
    {
        // 卡片靠它把「未连接 · 点下方「连接」」换成「已断开 · 不自动重连」。
        // 状态流推来的更新不带这个标记（Held = null），若按 false 处理，
        // 一条迟到的「离线」就会把它抹掉，人看到的又是「后台会自动连」的假话
        Rig rig = new Rig(("a", DeviceStatusType.Success));

        rig.Devices.RaiseStatus(new DeviceStatusUpdate {
            RouteId = "a", IsConnected = false, Status = DeviceStatusType.Offline, Held = true,
        });
        Assert.IsTrue(rig.Dev("a").IsHeld);

        rig.Devices.RaiseStatus(new DeviceStatusUpdate {
            RouteId = "a", IsConnected = false, Status = DeviceStatusType.Offline,
        });
        Assert.IsTrue(rig.Dev("a").IsHeld, "不带标记的状态更新不能改它");

        rig.Devices.RaiseStatus(new DeviceStatusUpdate {
            RouteId = "a", IsConnected = false, Status = DeviceStatusType.Connecting, Held = false,
        });
        Assert.IsFalse(rig.Dev("a").IsHeld, "点了「连接」就撤掉");
    }

    [TestMethod]
    public void 卡片主按钮_通着时断开_不通时连接()
    {
        Rig rig = new Rig(("on", DeviceStatusType.Success), ("off", DeviceStatusType.Offline));

        rig.Vm.ToggleCommand.Execute(rig.Dev("on"));
        rig.Vm.ToggleCommand.Execute(rig.Dev("off"));

        CollectionAssert.AreEqual(new[] { "on" }, rig.Devices.Disconnected);
        CollectionAssert.AreEqual(new[] { "off" }, rig.Devices.Connected);
    }

    // ============================================================================
    // 删除
    // ============================================================================

    [TestMethod]
    public void 删除前先问_并告诉名下有几条变量()
    {
        Rig rig = new Rig(("a", DeviceStatusType.Offline));
        rig.SeedVars("a", 3);
        rig.SeedVars("b", 2);

        rig.Vm.RemoveCommand.Execute(rig.Dev("a"));

        Assert.HasCount(1, rig.Asked);
        Assert.AreEqual(3, rig.Asked[0].VariableCount);
    }

    [TestMethod]
    public void 不确认就不删()
    {
        Rig rig = new Rig(("a", DeviceStatusType.Offline));
        rig.SeedVars("a", 3);
        rig.Answer = (false, true);

        rig.Vm.RemoveCommand.Execute(rig.Dev("a"));

        Assert.AreEqual(1, rig.Vm.DeviceCount);
        Assert.HasCount(3, rig.Vars.Items);
    }

    [TestMethod]
    public void 勾了连同变量_设备删掉后只删它名下的变量()
    {
        Rig rig = new Rig(("a", DeviceStatusType.Offline), ("b", DeviceStatusType.Offline));
        rig.SeedVars("a", 3);
        rig.SeedVars("b", 2);

        rig.Vm.RemoveCommand.Execute(rig.Dev("a"));

        Assert.AreEqual(1, rig.Vm.DeviceCount);
        Assert.HasCount(2, rig.Vars.Items);
        Assert.IsTrue(rig.Vars.Items.All(v => v.DeviceId == "b"));
    }

    [TestMethod]
    public void 没勾连同变量_变量保留()
    {
        Rig rig = new Rig(("a", DeviceStatusType.Offline));
        rig.SeedVars("a", 3);
        rig.Answer = (true, false);

        rig.Vm.RemoveCommand.Execute(rig.Dev("a"));

        Assert.AreEqual(0, rig.Vm.DeviceCount);
        Assert.HasCount(3, rig.Vars.Items);
    }

    [TestMethod]
    public void 引擎注销失败时_设备与变量都留着_并报错()
    {
        Rig rig = new Rig(("a", DeviceStatusType.Offline));
        rig.SeedVars("a", 3);
        rig.Devices.RemoveSucceeds = false;

        rig.Vm.RemoveCommand.Execute(rig.Dev("a"));

        Assert.AreEqual(1, rig.Vm.DeviceCount);
        Assert.HasCount(3, rig.Vars.Items, "设备没删成，变量不能先没了");
        Assert.HasCount(1, rig.Errors);
    }

    [TestMethod]
    public void 注销失败后改选保留变量再删_不沿用上一次的勾选()
    {
        Rig rig = new Rig(("a", DeviceStatusType.Offline));
        rig.SeedVars("a", 3);

        // 第一次：勾了连同变量，但引擎注销失败
        rig.Devices.RemoveSucceeds = false;
        rig.Vm.RemoveCommand.Execute(rig.Dev("a"));

        // 第二次：这次选保留变量，注销成功
        rig.Devices.RemoveSucceeds = true;
        rig.Answer = (true, false);
        rig.Vm.RemoveCommand.Execute(rig.Dev("a"));

        Assert.AreEqual(0, rig.Vm.DeviceCount);
        Assert.HasCount(3, rig.Vars.Items);
    }

    [TestMethod]
    public void 没挂确认框时一律不删()
    {
        Rig rig = new Rig(("a", DeviceStatusType.Offline));
        rig.Vm.ConfirmRemove = null;

        rig.Vm.RemoveCommand.Execute(rig.Dev("a"));

        Assert.AreEqual(1, rig.Vm.DeviceCount);
    }

    // ============================================================================
    // 保存前的连接参数校验
    //
    // 放过去的话，注册路由时会被插件按「配置本身有问题」拒绝，而那条路径会把本地
    // 配置一起删掉：操作员看到一句英文报错，刚填的一屏全没了。
    // ============================================================================

    [TestMethod]
    public void 串口设备没填串口号_不保存_并说清可以手输()
    {
        Rig rig = new Rig();

        string error = rig.Vm.SaveDevice(new DeviceInfo {
            Name = "温控", Protocol = "panasonic-mewtocol", TransportKind = "Serial", SerialPort = "",
        }, isNew: true);

        Assert.IsEmpty(rig.Devices.Items, "没存下去");
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "串口号");
        StringAssert.Contains(error, "COM3", "下拉是空的时候，得告诉人还能手输");
        Assert.IsEmpty(rig.Errors, "校验错误就地显示，不走弹框——弹框前页面会把面板收起来");
    }

    [TestMethod]
    public void 以太网设备没填IP_不保存()
    {
        Rig rig = new Rig();

        string error = rig.Vm.SaveDevice(new DeviceInfo {
            Name = "贴片机", Protocol = "modbus-tcp", TransportKind = "Tcp", Ip = "", Port = 502,
        }, isNew: true);

        Assert.IsEmpty(rig.Devices.Items);
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "IP");
    }

    [TestMethod]
    public void 连接参数齐了就照常保存()
    {
        Rig rig = new Rig();

        Assert.IsNull(rig.Vm.SaveDevice(new DeviceInfo {
            Name = "温控", Protocol = "panasonic-mewtocol", TransportKind = "Serial",
            SerialPort = "COM3", BaudRate = 9600,
        }, isNew: true));
        Assert.IsNull(rig.Vm.SaveDevice(new DeviceInfo {
            Name = "贴片机", Protocol = "modbus-tcp", TransportKind = "Tcp", Ip = "192.168.1.10", Port = 502,
        }, isNew: true));

        Assert.HasCount(2, rig.Devices.Items);
        Assert.IsEmpty(rig.Errors);
    }

    // ============================================================================
    // 两台设备不能指向同一台 PLC
    //
    // 宿主会以 RouteConflict 拒绝第二条；在表单里就拦下，人当场就知道要改哪一台，
    // 而不是存下一台永远连不上的设备。
    // ============================================================================

    [TestMethod]
    public void 和另一台同协议同地址同端口同站号_不保存_并说出是哪一台()
    {
        Rig rig = Rig.Seeded(new DeviceInfo {
            Id = "b", Name = "贴片机-B", Protocol = "modbus-tcp", TransportKind = "Tcp",
            Ip = "192.168.1.10", Port = 502, Station = "1",
        });

        string error = rig.Vm.SaveDevice(new DeviceInfo {
            Name = "贴片机-A", Protocol = "Modbus-TCP", TransportKind = "Tcp",
            Ip = " 192.168.1.10 ", Port = 502, Station = "1",
        }, isNew: true);

        Assert.IsNotNull(error, "大小写、首尾空白不同也是同一台");
        StringAssert.Contains(error, "贴片机-B");
        Assert.HasCount(1, rig.Devices.Items, "没存下去");
    }

    [TestMethod]
    public void 不同串口上的同号从站_是两台设备_照常保存()
    {
        Rig rig = Rig.Seeded(new DeviceInfo {
            Id = "a", Name = "温控-1", Protocol = "modbus-rtu", TransportKind = "Serial",
            SerialPort = "COM3", Station = "1",
        });

        Assert.IsNull(rig.Vm.SaveDevice(new DeviceInfo {
            Name = "温控-2", Protocol = "modbus-rtu", TransportKind = "Serial",
            SerialPort = "COM4", Station = "1",
        }, isNew: true), "两条独立 485 总线各挂一个 1 号站，是现场最常见的接法");

        string error = rig.Vm.SaveDevice(new DeviceInfo {
            Name = "温控-3", Protocol = "modbus-rtu", TransportKind = "Serial",
            SerialPort = "com3", Station = "1",
        }, isNew: true);
        StringAssert.Contains(error, "温控-1", "同一个口、同一个站号就是同一台");
    }

    /// <summary>
    /// TCP 端口非正数：就地拦下，不存。
    /// </summary>
    /// <remarks>
    /// 存出端口 0 会在连接时报「invalid TCP endpoint」，那条信息看不出是端口的问题。
    /// 此前表单还会把 0 悄悄换成 502，校验连原始输入都看不到。
    /// 口径与 Web 端一致（WebDeviceService 的 Validate）。
    /// </remarks>
    [TestMethod]
    public void TCP端口非正数_拒绝保存()
    {
        Rig rig = Rig.Seeded();

        string error = rig.Vm.SaveDevice(new DeviceInfo {
            Name = "PLC", Protocol = "modbus-tcp", TransportKind = "Tcp",
            Ip = "10.0.0.1", Port = 0, Station = "1",
        }, isNew: true);

        StringAssert.Contains(error, "端口", "要说清是端口的问题，而不是等连接时报一句看不懂的英文");
    }

    /// <summary>串口路由不校验端口：它本来就不用端口。</summary>
    [TestMethod]
    public void 串口路由_端口为零_照常保存()
    {
        Rig rig = Rig.Seeded();

        Assert.IsNull(rig.Vm.SaveDevice(new DeviceInfo {
            Name = "温控", Protocol = "modbus-rtu", TransportKind = "Serial",
            SerialPort = "COM3", Station = "1", Port = 0,
        }, isNew: true));
    }

    [TestMethod]
    public void 编辑自己_不算和自己撞()
    {
        DeviceInfo self = new DeviceInfo {
            Id = "a", Name = "贴片机", Protocol = "modbus-tcp", TransportKind = "Tcp",
            Ip = "192.168.1.10", Port = 502, Station = "1",
        };
        Rig rig = Rig.Seeded(self);

        Assert.IsNull(rig.Vm.SaveDevice(new DeviceInfo {
            Id = "a", Name = "贴片机（改名）", Protocol = "modbus-tcp", TransportKind = "Tcp",
            Ip = "192.168.1.10", Port = 502, Station = "1",
        }, isNew: false));
    }
}
