# 从站仿真器

现场没有真 PLC 时的替身。调试协议、验证界面连接状态、跑真机验证脚本都靠它们。

| 工程 | 协议 | 产物 | 目标框架 |
|---|---|---|---|
| `CommunicationKernel.Simulators.ModbusTcp` | Modbus TCP（控制台） | `Modbus TCP Slave.exe` | net10.0 |
| `CommunicationKernel.Simulators.Mewtocol` | 松下 MEWTOCOL（WinForms） | `MEWTOCOL Slave.exe` | net10.0-windows |
| `CommunicationKernel.Simulators.SiemensS7` | 西门子 S7（控制台） | `SiemensS7 Slave.exe` | net10.0-windows |

主站侧的第三方参考实现在 `tools/主站仿真器/`，那是客户端，不在本解决方案内。

## 构建与运行

```bash
dotnet build tools/CommunicationKernel.Simulators.slnx
```

Modbus 从站：

```bash
dotnet run --project tools/从站仿真器/CommunicationKernel.Simulators.ModbusTcp -- --port 502 --verbose
```

| 选项 | 说明 |
|---|---|
| `--port <n>` | 监听端口，默认 502；传 0 由系统分配 |
| `--any` | 绑定全部网卡，允许其他机器连接（**默认只绑回环**） |
| `--verbose`, `-v` | 逐条打印连接与请求 |

默认只绑回环是有意的：仿真器会无条件应答任何请求，绑到全网卡等于在网段里放了一台谁都能读写的假 PLC。

## Modbus 从站的两处刻意行为

只实现 `0x03` 读保持寄存器与 `0x06` 写单个寄存器，其余功能码回异常码 `0x01`。但有两处刻意做对，因为做错了会把被测方的 bug 掩盖掉：

- **越界读回 `0x02`（非法数据地址）**，与真实从站一致。直接回一堆 0 的话，地址配错看起来像「读到了全 0」。
- **寄存器预置为 1..1024** 而不是全 0。读回全 0 时分不清「读到了」还是「根本没读」。

## 为什么单独一个解决方案

打开 [仿真器解决方案](../CommunicationKernel.Simulators.slnx)，不要加进主解决方案。

本目录的 `Directory.Build.props` 刻意不继承仓库根目录那份——MSBuild 向上查找遇到第一个就停。原因：Mewtocol 与 SiemensS7 是从 .NET Framework 4.8.1 迁来的老代码，根目录开着 `Nullable=enable` 与 `TreatWarningsAsErrors=true`，套上去会炸出一片与功能无关的警告并直接变成编译错误。

仿真器不参与产品构建。

## 沿革

**2026-10-18 迁到现代 .NET**：Mewtocol 与 SiemensS7 原是 .NET Framework 4.8.1 的老式 csproj，放在已删除的 `old/` 里。迁到 SDK 式工程，删掉 `App.config` 与 `Properties/AssemblyInfo.cs`。起因是开发机只装了 .NET SDK、没有 MSBuild，老式工程根本编不了。顺带修掉 `SiemensS7 Slabe` 的拼写，并把 `RootNamespace` 对齐到代码实际用的 `S7Sim`。

**2026-10-18 Modbus 从站独立成工程**：原先只以内部类的形式存在于一个压测工具里（该工具已于同日移除），出了那个进程就用不上。真机验证时每次都要现写一个最小应答器，同一份东西重复造了很多遍。独立成工程后，联调、真机验证、手工点测用的是同一份实现——行为对不上时不必再追问「你那边用的是哪个应答器」。

## 已知遗留

- `CommunicationKernel.Simulators.Mewtocol/tests/ContactProtocolChecks.cs` 是一个独立的协议自检脚本，**自带 `static Main`**，因此在 csproj 里用 `<Compile Remove="tests/**" />` 排除——不排除会与 `Program.cs` 撞入口点（CS0017）。要启用需单独建一个工程。
