#nullable disable

// -----------------------------------------------------------------------------
// 文件: Domain/Models/LineConfig.cs
// 层级: UI 层 — WPF 数据模型
// 作用: 产线编排的数据模型：一条线由哪些工站组成、每个工站的点位落在哪条变量上。
//
// 与 Web 端的关系：
//   Web 端的同一份模型在 CommunicationKernel.UI.WebMaster/Services/Lines/WebLineStore.cs。
//   两端<b>各存各的配置</b>（本端 config\lines.json，Web 端 config\web-lines.json），
//   也各有一份模型代码。改这里的语义时，那边通常也要改——漏了不会报错，
//   只会在现场表现为「两个上位机对同一条线的判断不一样」。
//
// 这里只有数据，没有判断：
//   状态怎么算、报警算不算命中、启停怎么下发，都不在本文件。
//   模型一旦掺进判断，产线配置页和 MES 监控页就会各自依赖它的一部分行为，
//   以后想改判断规则得先拆依赖。
//
// 报警条件（AlarmOp / AlarmOpInfo）直接用 Hosting.Sdk 里那一份，不另写：
//   判定逻辑两端本来就该一致，它又不依赖任何界面。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using CommunicationKernel.Hosting.Sdk;

namespace CommunicationKernel.UI.Wpf.Domain.Models
{
    /// <summary>
    /// 一个点位：指向某条变量，外加「写什么」和「怎么写」。
    /// </summary>
    public sealed class PointRef
    {
        /// <summary>变量 Id。空串表示未选择。</summary>
        public string VariableId { get; set; } = "";

        /// <summary>
        /// 写入值。
        /// </summary>
        /// <remarks>
        /// 只对启动 / 停止 / 复位这类写点位有意义，状态点位是只读的。
        /// 存字符串而不是数值：点位可能是 Bool、Int16、也可能是 Hex 字，
        /// 用哪种数值类型都会在另外两种上失真。
        /// </remarks>
        public string WriteValue { get; set; } = "1";

        /// <summary>
        /// 脉冲时长（毫秒）。0 表示不脉冲，直接写入并保持。
        /// </summary>
        /// <remarks>
        /// 脉冲＝写入后过这么久自动写 0。PLC 侧多用上升沿触发，
        /// 一直保持 1 会让下一次触发丢失；而人手动写 0 又常常忘。
        /// </remarks>
        public int PulseMs { get; set; } = 300;

        /// <summary>有没有选过变量。派生量，不落盘。</summary>
        [JsonIgnore]
        public bool Bound => !string.IsNullOrWhiteSpace(VariableId);
    }

    /// <summary>
    /// 状态点位读出来的值，对应哪一种状态。
    /// </summary>
    /// <remarks>
    /// 存字符串而不是整数：状态字在不同 PLC 上可能是 1/2/3，也可能是
    /// 十六进制或位组合，界面上原样比对最不容易出错。
    /// </remarks>
    public sealed class StateMap
    {
        /// <summary>运行。</summary>
        public string Run { get; set; } = "1";

        /// <summary>停止。</summary>
        public string Stop { get; set; } = "0";

        /// <summary>报警。</summary>
        public string Alarm { get; set; } = "2";

        /// <summary>复制一份。工站要「单独覆盖」整线映射时用。</summary>
        public StateMap Clone() => new StateMap { Run = Run, Stop = Stop, Alarm = Alarm };
    }

    /// <summary>
    /// 一条报警规则：某条变量满足某个条件时，算作一条报警。
    /// </summary>
    public sealed class AlarmRule
    {
        /// <summary>规则 Id，界面上按它定位与删除。</summary>
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        /// <summary>判断哪条变量。</summary>
        public string VariableId { get; set; } = "";

        /// <summary>判断方式。取自 Hosting.Sdk，两端共用同一套语义。</summary>
        public AlarmOp Op { get; set; } = AlarmOp.BitSet;

        /// <summary>比较对象：位号、阈值或期望值，随 <see cref="Op"/> 而定。</summary>
        public string Operand { get; set; } = "0";

        /// <summary>报警标题。留空时由界面按「工站名 + 条件」拼一个。</summary>
        public string Title { get; set; } = "";

        /// <summary>故障代码，现场对着设备手册查的那个。</summary>
        public string Code { get; set; } = "";

        /// <summary>是否严重。严重报警要处理并确认，预警只提示。</summary>
        public bool Critical { get; set; } = true;

        /// <summary>处理建议，显示在报警详情里。</summary>
        public string Advice { get; set; } = "";
    }

    /// <summary>
    /// 产线上可以下发的一个参数（节拍设定、配方号、宽度设定这一类）。
    /// </summary>
    /// <remarks>
    /// 定义在产线上、绑定在工站上：一条线说「我有一个『一轨宽度』」，
    /// 线上每台设备各自指出这个设定落在自己的哪条变量上——同一个参数在不同品牌的
    /// PLC 上地址、数据类型都不一样，这正是启停点位已经在做的事。
    /// <para>
    /// 这里<b>只有名字和单位</b>，没有值。值是操作员在监控页当场填的，
    /// 存进配置就成了「上次发的是多少」，而那件事该由设备回答。
    /// </para>
    /// </remarks>
    public sealed class LineParam
    {
        /// <summary>参数 Id，工站那边按它去认。</summary>
        /// <remarks>
        /// 用 Id 而不是拿名字当键：改个名字就让全线的绑定失效，
        /// 而改名恰恰是配置阶段最常做的事。
        /// </remarks>
        public string Id { get; set; } = Guid.NewGuid().ToString("N").Substring(0, 8);

        /// <summary>参数名，例如「一轨宽度」。</summary>
        public string Name { get; set; } = "";

        /// <summary>单位，例如 <c>mm</c>、<c>s</c>。可空。</summary>
        public string Unit { get; set; } = "";

        /// <summary>
        /// 回显保留几位小数。
        /// </summary>
        /// <remarks>
        /// 只管显示，写下去的换算仍由各工站那条变量自己的小数位负责。
        /// 但显示必须由参数统一定，否则「各站设定不一致」会误报：同一个宽度，
        /// 甲站的变量配 1 位小数读出 340.0、乙站配 2 位读出 340.00，
        /// 两个字符串不相等，界面就报一次根本不存在的不一致。
        /// </remarks>
        public int Decimals { get; set; }
    }

    /// <summary>某个工站把某个参数落在哪条变量上。</summary>
    /// <remarks>
    /// 没有这一条就是这一站没有这个参数——下发时跳过它，不算错。
    /// 一条线上「全部工站都有宽度设定」本来就不成立。
    /// </remarks>
    public sealed class ParamBind
    {
        /// <summary>对应 <see cref="LineParam.Id"/>。</summary>
        public string ParamId { get; set; } = "";

        /// <summary>落在这条变量上。空串等同于没绑。</summary>
        public string VariableId { get; set; } = "";
    }

    /// <summary>
    /// 工艺流上的一个工站，即一台参与节拍的设备。
    /// </summary>
    public sealed class StationInfo
    {
        /// <summary>
        /// 该工站对应的设备路由 Id。
        /// </summary>
        /// <remarks>
        /// 名称、协议、连接一律不存——它们属于设备管理。
        /// 存一份副本的话，设备改名后产线里还是旧名字，且没有任何提示。
        /// </remarks>
        public string RouteId { get; set; } = "";

        /// <summary>状态点位（只读）。</summary>
        public PointRef State { get; set; } = new PointRef();

        /// <summary>启动点位。</summary>
        public PointRef Start { get; set; } = new PointRef();

        /// <summary>停止点位。</summary>
        public PointRef Stop { get; set; } = new PointRef();

        /// <summary>复位点位。</summary>
        public PointRef Reset { get; set; } = new PointRef();

        /// <summary>
        /// 本站独有的状态映射；null 表示继承整线。
        /// </summary>
        /// <remarks>
        /// 默认继承：一条线上的设备多数来自同一家、状态字约定相同，
        /// 逐站填一遍既啰嗦又容易填错一个。确实不同的那台再单独覆盖。
        /// </remarks>
        public StateMap StateMap { get; set; }

        /// <summary>本站的报警规则。</summary>
        public List<AlarmRule> Alarms { get; set; } = new List<AlarmRule>();

        /// <summary>报警详情里「关联实时数据」要列出的变量 Id。</summary>
        public List<string> RelatedVariableIds { get; set; } = new List<string>();

        /// <summary>工站卡片状态下方那行数字取自哪条变量。空串表示不显示。</summary>
        public string SubValueVariableId { get; set; } = "";

        /// <summary>本站为产线上那些可下发参数各自指定的变量。</summary>
        /// <remarks>
        /// 只存绑了的。没这一条就是这一站没有这个参数，下发时跳过。
        /// </remarks>
        public List<ParamBind> Params { get; set; } = new List<ParamBind>();

        /// <summary>四个点位里已选择的个数，供界面显示 <c>2/4</c> 这样的进度。</summary>
        /// <remarks>
        /// 派生量，不落盘。
        /// <para>
        /// <b>不含</b>可下发参数：参数按定义就是可选的，某一站没有「宽度设定」
        /// 是常态而不是漏配。算进来的话，只要线上定义了参数，
        /// 全线工站会集体被标成「点位没选全」。
        /// </para>
        /// </remarks>
        [JsonIgnore]
        public int BoundCount =>
            (State.Bound ? 1 : 0) + (Start.Bound ? 1 : 0) + (Stop.Bound ? 1 : 0) + (Reset.Bound ? 1 : 0);

        /// <summary>本站把某个参数落在哪条变量上；没绑时返回空串。</summary>
        /// <param name="paramId">参数 Id。</param>
        public string ParamVariableId(string paramId)
        {
            // 没绑过这个参数时返回空串，调用方据此跳过本站
            foreach (ParamBind b in Params)
            {
                if (string.Equals(b.ParamId, paramId, StringComparison.Ordinal))
                    return b.VariableId ?? "";
            }
            return "";
        }

        /// <summary>把某个参数绑到某条变量上；传空串即解绑。</summary>
        /// <param name="paramId">参数 Id。</param>
        /// <param name="variableId">变量 Id；空串表示这一站没有这个参数。</param>
        public void BindParam(string paramId, string variableId)
        {
            if (string.IsNullOrWhiteSpace(paramId)) return;

            ParamBind existing = null;
            foreach (ParamBind b in Params)
            {
                if (string.Equals(b.ParamId, paramId, StringComparison.Ordinal)) { existing = b; break; }
            }

            // 解绑就把条目删掉，而不是留一条空的：留着的话，
            // 产线上那个参数被删除之后，这条指向不存在参数的垃圾会一直躺在配置里
            if (string.IsNullOrWhiteSpace(variableId))
            {
                if (existing != null) Params.Remove(existing);
                return;
            }

            if (existing == null)
                Params.Add(new ParamBind { ParamId = paramId, VariableId = variableId });
            else
                existing.VariableId = variableId;
        }
    }

    /// <summary>
    /// 归属某条线、但不在工艺流上的设备（变频器、伺服、温湿度计这一类）。
    /// </summary>
    /// <remarks>
    /// 这类设备<b>只监视、不控制</b>：给它们配启停按钮既没有意义，也是误触的来源。
    /// 因此这里没有任何点位，只有「要显示哪几条变量」。
    /// </remarks>
    public sealed class SoloDeviceInfo
    {
        /// <summary>设备路由 Id。</summary>
        public string RouteId { get; set; } = "";

        /// <summary>卡片上要显示的变量 Id。</summary>
        public List<string> FieldVariableIds { get; set; } = new List<string>();
    }

    /// <summary>
    /// 一个 KPI 取值口：要么取自某条变量，要么是个常量。
    /// </summary>
    /// <remarks>
    /// 目标产量这类指标本来就不来自 PLC，必须允许填常量；
    /// 而班次产量通常来自计数器变量。两种都得支持，界面按哪个非空来判。
    /// </remarks>
    public sealed class KpiItem
    {
        /// <summary>取自哪条变量。空串表示用常量。</summary>
        public string VariableId { get; set; } = "";

        /// <summary>常量值。<see cref="VariableId"/> 非空时忽略。</summary>
        public string Constant { get; set; } = "";

        /// <summary>单位，只影响显示。</summary>
        public string Unit { get; set; } = "";
    }

    /// <summary>
    /// 一条产线。
    /// </summary>
    public sealed class LineInfo
    {
        /// <summary>产线 Id。</summary>
        public string Id { get; set; } = Guid.NewGuid().ToString("N").Substring(0, 8);

        /// <summary>产线名，显示在监控页与配置页左栏。</summary>
        public string Name { get; set; } = "";

        /// <summary>
        /// 线主控设备的路由 Id。空串表示没有，这是常态。
        /// </summary>
        /// <remarks>
        /// <b>它不参与启停。</b>一条产线由一个个工站控制器组成，整线启动是把启动
        /// 挨个写给每一台工站，没有凌驾其上的那一台。这里只在现场确实另有一台
        /// 线主控 PLC 时才填，用途仅限三项：整线状态点位、产线级报警、KPI 取值。
        /// </remarks>
        public string ControllerRouteId { get; set; } = "";

        /// <summary>整线状态点位（只读），取自线主控。没有线主控时由工站推导。</summary>
        public PointRef State { get; set; } = new PointRef();

        /// <summary>整线状态映射，工站默认继承这一份。</summary>
        public StateMap StateMap { get; set; } = new StateMap();

        /// <summary>产线级报警规则（安全门、急停、气压等）。</summary>
        public List<AlarmRule> Alarms { get; set; } = new List<AlarmRule>();

        /// <summary>
        /// 这条线可以下发的参数。
        /// </summary>
        /// <remarks>
        /// 和启停一样，<b>没有「整线参数寄存器」这种东西</b>：参数定义在线上，
        /// 但真正写下去的是每台工站自己的那条变量。
        /// </remarks>
        public List<LineParam> Params { get; set; } = new List<LineParam>();

        /// <summary>工艺流工站，<b>列表顺序即工艺顺序</b>。</summary>
        /// <remarks>
        /// 不另设 Order 字段：两份顺序信息迟早会打架，而列表顺序本身
        /// 就是 json 里可读、可手改、可拖动重排的唯一真相。
        /// </remarks>
        public List<StationInfo> Stations { get; set; } = new List<StationInfo>();

        /// <summary>线内离散设备。</summary>
        public List<SoloDeviceInfo> Solo { get; set; } = new List<SoloDeviceInfo>();

        /// <summary>班次产量。</summary>
        public KpiItem Output { get; set; } = new KpiItem { Unit = "pcs" };

        /// <summary>班次目标。</summary>
        public KpiItem Target { get; set; } = new KpiItem { Constant = "1500" };

        /// <summary>良率。</summary>
        public KpiItem Yield { get; set; } = new KpiItem { Unit = "%" };

        /// <summary>节拍。</summary>
        public KpiItem Cycle { get; set; } = new KpiItem { Unit = "s" };

        /// <summary>整线加工站的报警规则总条数，供配置页显示。派生量，不落盘。</summary>
        [JsonIgnore]
        public int AlarmCount => Alarms.Count + Stations.Sum(s => s.Alarms.Count);

        /// <summary>还有几处点位没选，供配置页显示。派生量，不落盘。</summary>
        /// <remarks>
        /// 只数工站那四个点位。整线状态点位是可选的（没有线主控时由工站推导），
        /// 数进来会让一条配好的线永远显示「还差 1 处」。
        /// </remarks>
        [JsonIgnore]
        public int UnboundCount => Stations.Sum(s => 4 - s.BoundCount);
    }
}
