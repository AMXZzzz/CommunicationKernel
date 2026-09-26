#nullable disable

// -----------------------------------------------------------------------------
// 文件: Domain/Models/DeviceTemplate.cs
// 层级: UI 层 — 数据模型
// 作用: 寄存器模板：一台设备「有哪些功能」的清单——名称、类型、读写方向、备注。
//
// 模板里<b>没有地址</b>。地址是每一台设备各自的，同型号设备装在不同产线上，
// 寄存器起始地址往往不同；把地址写进模板，等于假设全厂同型号设备接线完全一致。
// 地址在变量表按设备逐条填写，模板负责的是「该有哪些条」。
//
// 与 Web 端的关系：
//   对应 CommunicationKernel.UI.WebMaster/Services/Templates/WebTemplateStore.cs
//   里的 WebDeviceTemplate / WebDeviceTemplateSlot，字段逐个对应。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

using CommunicationKernel.UI.Wpf.Domain.Enums;

namespace CommunicationKernel.UI.Wpf.Domain.Models {

    /// <summary>模板里的一个功能槽。</summary>
    public sealed class TemplateSlot {

        /// <summary>功能名，例如「启动」「实际转速」。同步到变量表时按它对齐。</summary>
        public string Name { get; set; } = "";

        /// <summary>数据类型。</summary>
        public VariableDataType DataType { get; set; } = VariableDataType.Int16;

        /// <summary>备注，同步过去写进变量的说明。</summary>
        public string Note { get; set; } = "";

        /// <summary>
        /// 长度；0 表示按类型取默认值。
        /// </summary>
        /// <remarks>
        /// 只对变长类型（String / Hex）有意义。定长类型上填了也会被忽略，
        /// 由同步时统一按类型算——否则一个填了 8 的 Int16 会读出 8 个寄存器。
        /// </remarks>
        public int Length { get; set; }

        /// <summary>
        /// 读写方向。
        /// </summary>
        /// <remarks>
        /// 由模板统一管：一台变频器哪些能写、哪些只能读，是设备的固有属性，
        /// 随模板下发省得逐台逐条重标。
        /// </remarks>
        public VariableAccess Access { get; set; } = VariableAccess.ReadWrite;

        /// <summary>显示时保留几位小数。</summary>
        public int Decimals { get; set; }

        /// <summary>深拷贝。</summary>
        /// <returns>一份互不影响的副本。</returns>
        public TemplateSlot Clone() => new TemplateSlot {
            Name = Name,
            DataType = DataType,
            Note = Note,
            Length = Length,
            Access = Access,
            Decimals = Decimals,
        };
    }

    /// <summary>一个寄存器模板。</summary>
    public sealed class DeviceTemplate {

        /// <summary>模板 Id。</summary>
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        /// <summary>模板名，例如「三菱变频器 FR-E700」。</summary>
        public string Name { get; set; } = "";

        /// <summary>
        /// 引用的其它模板 Id，按顺序展开。
        /// </summary>
        /// <remarks>
        /// 让「通用启停」这类公共部分只写一次。展开顺序即此列表顺序，
        /// 自有槽位排在全部引用之后——因此同名时自有的那个生效。
        /// </remarks>
        public List<string> Includes { get; set; } = new List<string>();

        /// <summary>本模板自己定义的功能槽。</summary>
        public List<TemplateSlot> Slots { get; set; } = new List<TemplateSlot>();
    }

    /// <summary>
    /// 展开后的一个功能槽，额外带上它的来源。
    /// </summary>
    /// <remarks>
    /// 界面要按行标出「这一项是自有还是从谁那儿来的」——只有自有项能就地编辑，
    /// 继承项要到来源模板里改。不给来源的话，操作员对着一张混合表无从判断哪些能动。
    /// </remarks>
    public sealed class ResolvedSlot {

        /// <param name="slot">槽位定义。</param>
        /// <param name="sourceId">来源模板 Id；自有时为空串。</param>
        /// <param name="sourceName">来源模板名；自有时为空串。</param>
        public ResolvedSlot(TemplateSlot slot, string sourceId, string sourceName) {
            Slot = slot;
            SourceTemplateId = sourceId ?? "";
            SourceTemplateName = sourceName ?? "";
        }

        /// <summary>槽位定义。</summary>
        public TemplateSlot Slot { get; }

        /// <summary>来源模板 Id；自有时为空串。</summary>
        public string SourceTemplateId { get; }

        /// <summary>来源模板名；自有时为空串。</summary>
        public string SourceTemplateName { get; }

        /// <summary>是不是本模板自己定义的。</summary>
        public bool IsOwn => SourceTemplateId.Length == 0;
    }
}
