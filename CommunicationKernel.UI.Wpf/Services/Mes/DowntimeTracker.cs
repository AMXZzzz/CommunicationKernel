#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/Mes/DowntimeTracker.cs
// 层级: UI 层 — WPF MES 的停机计时
// 作用: 回答「这条线距上次确认在运行有多久」。
//
// 与 Web 端的关系：
//   对应 CommunicationKernel.UI.WebMaster/Services/Mes/DowntimeTracker.cs，规则一致。
//
// 为什么单独成一个类：
//   它是个<b>有状态的小机器</b>——要记住见没见过这条线跑起来、从哪一刻开始停的。
//   Web 端混在快照计算里的时候出过一次错：程序刚起来就看见一条停着的线，
//   代码拿「第一次看见它没在跑」当起点开始计时，于是一条从没配过控制器的产线
//   显示出「已停机 01:18:35」。那个数字其实是本程序开了多久，与产线毫无关系。
//
//   这种错不会报任何异常，界面上是个格式完全正确的时长，
//   而它会被拿去算稼动率。所以把规则拎出来单独测。
//
// 本类不碰界面也不碰通讯，只认「现在在不在跑」和「现在几点」。
// -----------------------------------------------------------------------------

using System;

namespace CommunicationKernel.UI.Wpf.Services.Mes
{
    /// <summary>一条产线的停机计时。非线程安全，调用方负责加锁。</summary>
    public sealed class DowntimeTracker
    {
        /// <summary>本进程见过这条线在跑没有。</summary>
        /// <remarks>
        /// 这一位决定敢不敢报数。没见过它跑就没有起点，
        /// 任何数字都只是「本程序开了多久」。
        /// </remarks>
        private bool _seenRun;

        /// <summary>从运行状态掉下来的那一刻；还在跑或从没跑过时为 null。</summary>
        private DateTime? _downSince;

        /// <summary>没有数可报时显示的短横。</summary>
        public const string None = "—";

        /// <summary>
        /// 推进一拍，返回这一刻该显示的停机时长。
        /// </summary>
        /// <param name="running">这条线此刻是不是在运行。</param>
        /// <param name="now">当前时刻。由调用方传入，测试才好控制。</param>
        /// <returns>形如 <c>00:08:25</c>；报不了时是 <see cref="None"/>。</returns>
        /// <remarks>
        /// 三种情况：
        /// <list type="number">
        ///   <item>在跑 —— 记下「见过它跑」，清掉起点，给短横。
        ///         清起点是必须的：下次停下来是新的一段，不接着上一段算。</item>
        ///   <item>没在跑，但从没见过它跑 —— 给短横。不知道就是不知道。</item>
        ///   <item>没在跑，且见过它跑 —— 从掉下来那一刻算到现在。</item>
        /// </list>
        /// </remarks>
        public string Tick(bool running, DateTime now)
        {
            if (running)
            {
                _seenRun = true;
                _downSince = null;
                return None;
            }

            if (!_seenRun) return None;

            // 第一次掉下来时记起点；之后一直用它
            if (_downSince == null) _downSince = now;

            TimeSpan d = now - _downSince.Value;

            // 时钟回拨（对时、夏令时）会算出负数，那种时长显示出来只会让人以为程序坏了
            if (d < TimeSpan.Zero) return "00:00:00";

            // 超过一天必须把天数写出来。TimeSpan 的 hh 只给「一天之内的小时数」，
            // 停了 25 小时会格式化成 01:00:00——那不是不精确，那是错的，
            // 而且错得刚好像「才停了一小时」。
            return d.TotalHours >= 24
                ? d.ToString(@"d\.hh\:mm\:ss")
                : d.ToString(@"hh\:mm\:ss");
        }
    }
}
