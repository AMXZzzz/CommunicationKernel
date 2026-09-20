// -----------------------------------------------------------------------------
// 文件: MSTestSettings.cs
// 层级: 测试
// 作用: MSTest 程序集级设置。与其余测试工程保持一致：按方法并行执行，
//       各测试必须自洽，不得共享可变静态状态。
//       另负责在整个程序集跑完之后清掉用例留下的临时目录。
//
// 本工程的用例会读写磁盘，因此每个用例必须用<b>自己的</b>临时文件——
// 共用一份的话，并行执行时彼此覆盖，失败还是随机出现的。
// -----------------------------------------------------------------------------

using System;
using System.IO;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace CommunicationKernel.Tests.Wpf;

/// <summary>程序集级的初始化与清理。</summary>
/// <remarks>MSTest 要求承载 AssemblyInitialize / AssemblyCleanup 的类标 [TestClass]。</remarks>
[TestClass]
public static class TestAssemblyHooks {

    /// <summary>用例临时目录的统一前缀。</summary>
    /// <remarks>
    /// 带前缀是为了能整批认出来：清理时按它匹配，绝不会误删 %TEMP% 里别人的东西。
    /// </remarks>
    public const string TempPrefix = "ck-wpf-tests-";

    /// <summary>
    /// 给一个测试类分配临时目录。
    /// </summary>
    /// <param name="tag">类名或用途，便于人工辨认。</param>
    /// <returns>已建好的目录路径。</returns>
    public static string NewTempDir(string tag) {
        string dir = Path.Combine(
            Path.GetTempPath(), TempPrefix + tag + "-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>开跑前先清掉上一次留下的目录。</summary>
    /// <param name="_">测试上下文，未使用。</param>
    /// <remarks>
    /// 上一次运行若被中途打断（调试时停下来是常事），清理就没机会执行。
    /// 开跑前扫一遍，保证 %TEMP% 里最多只攒下一次运行的量。
    /// </remarks>
    [AssemblyInitialize]
    public static void BeforeAll(TestContext _) => Sweep();

    /// <summary>
    /// 全部跑完之后清掉本次留下的目录。
    /// </summary>
    /// <remarks>
    /// 必须放在<b>程序集</b>级而不是类级：变量表的落盘是即发即忘的
    /// （<c>Task.Run(PersistAsync)</c>），没有可等待的句柄，最后一批写入常常
    /// 落在类清理之后。在每个用例的 Dispose 里删文件是在和后台线程赛跑——
    /// 删完它还会再写出来，于是 %TEMP% 里每跑一次就多一批文件。
    /// </remarks>
    [AssemblyCleanup]
    public static void AfterAll() => Sweep();

    /// <summary>删掉所有带前缀的临时目录。</summary>
    private static void Sweep() {
        string root = Path.GetTempPath();

        string[] dirs;
        try {
            dirs = Directory.GetDirectories(root, TempPrefix + "*");
        } catch {
            // %TEMP% 读不到就算了，清理失败不该让测试失败
            return;
        }

        foreach (string d in dirs) {
            // 还有句柄没放开时重试几轮；实在删不掉就留着，
            // 下一次运行的 BeforeAll 会再扫一遍
            for (int i = 0; i < 10; i++) {
                try {
                    Directory.Delete(d, recursive: true);
                    break;
                } catch {
                    System.Threading.Thread.Sleep(20);
                }
            }
        }
    }
}
