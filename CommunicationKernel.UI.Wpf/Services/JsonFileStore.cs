#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/JsonFileStore.cs
// 层级: UI 层 — WPF 服务（本地持久化）
// 作用: 把一份列表（或一个对象）原子地读写到 JSON 文件；读坏的文件挪去存档。
//       设备、产线、模板、设置等本地配置库都经它落盘。
//
// 为什么要原子写:
//   直接 File.WriteAllText 覆写时，写到一半掉电或进程被杀，留下的是一个被截断的 JSON，
//   下次启动整份配置全部丢失，且没有任何提示。先写同目录临时文件再 File.Replace，
//   任何时刻磁盘上要么是旧的完整文件、要么是新的完整文件。
//
// 为什么在本应用里、而不在 Hosting.Sdk:
//   它与通讯无关，是应用自己的本地存储细节。SDK 只放通讯客户端（gRPC 调用、DTO、
//   值编解码、错误码分类）；WPF 与 Web 是两个独立产品，各留一份，
//   一端改存储策略不会牵连另一端，也不会进 SDK 的公共 API。
//
// 刻意不做的事:
//   不持有状态、不做并发控制——调用方的配置库自己有锁，这里再加一层只会制造嵌套锁的机会。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace CommunicationKernel.UI.Wpf.Services
{
    /// <summary>
    /// 原子地把一份列表读写到 JSON 文件。所有方法都不抛异常。
    /// </summary>
    /// <remarks>
    /// 本类型不持有任何状态，也不做并发控制——调用方的配置库自己有锁，
    /// 在这里再加一层只会制造嵌套锁的机会。
    /// </remarks>
    public static class JsonFileStore
    {
        /// <summary>
        /// 统一的序列化选项。
        /// </summary>
        /// <remarks>
        /// <c>UnsafeRelaxedJsonEscaping</c> 是必须的：默认编码器会把中文设备名
        /// 转义成 \uXXXX，文件用记事本打开是一片乱码，现场排查时没法直接看配置。
        /// </remarks>
        private static readonly JsonSerializerOptions SerializerOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        };

        /// <summary>
        /// 从磁盘读取一份列表。
        /// </summary>
        /// <typeparam name="T">列表元素类型。</typeparam>
        /// <param name="path">文件绝对路径。</param>
        /// <param name="error">
        /// 读取失败时的描述，成功或文件不存在时为 null。
        /// 调用方通常把它写进应用日志。
        /// </param>
        /// <returns>
        /// 读到的列表；文件不存在、内容为 null、或解析失败时返回空列表。
        /// </returns>
        /// <remarks>
        /// 配置损坏不应阻止程序启动，因此这里以空列表继续。
        /// 但调用方拿着空列表的下一次保存会把原文件整个盖掉——
        /// 读失败时应先调 <see cref="Quarantine"/> 把原文件挪去存档，再以空列表继续。
        /// </remarks>
        public static List<T> Load<T>(string path, out string error)
            => Load<T>(path, null, out error);

        /// <summary>与 <see cref="Load{T}(string, out string)"/> 相同，但用调用方给的序列化选项。</summary>
        /// <typeparam name="T">列表元素类型。</typeparam>
        /// <param name="path">文件绝对路径。</param>
        /// <param name="options">序列化选项；为 null 时用默认选项。例如要把枚举读写成名字时挂上 JsonStringEnumConverter。</param>
        /// <param name="error">读取失败时的描述，成功或文件不存在时为 null。</param>
        /// <returns>读到的列表；失败时为空列表。</returns>
        public static List<T> Load<T>(string path, JsonSerializerOptions options, out string error)
        {
            error = null;

            try
            {
                // 首次启动尚无文件，返回空列表而非报错
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    return new List<T>();

                string json = File.ReadAllText(path);
                List<T> loaded = JsonSerializer.Deserialize<List<T>>(json, options ?? SerializerOptions);

                // 文件内容是字面量 null 时反序列化结果也是 null
                return loaded ?? new List<T>();
            }
            catch (Exception ex)
            {
                // 包括 IO 异常与 JSON 语法错误，两者对调用方是同一种处置
                error = "读取 " + path + " 失败: " + ex.Message;
                return new List<T>();
            }
        }

        /// <summary>
        /// 原子地把一份列表写入磁盘。
        /// </summary>
        /// <typeparam name="T">列表元素类型。</typeparam>
        /// <param name="path">文件绝对路径；所在目录会被自动创建。</param>
        /// <param name="items">要写入的内容。</param>
        /// <param name="error">写入失败时的描述，成功时为 null。</param>
        /// <returns>写入是否成功。</returns>
        /// <remarks>
        /// <b>先写临时文件再替换。</b>直接覆盖时若在写入中途断电或崩溃，
        /// 会留下一个被截断的 JSON，下次启动直接丢失全部配置。
        /// </remarks>
        public static bool Save<T>(string path, IEnumerable<T> items, out string error)
            => Save(path, items, null, out error);

        /// <summary>与 <see cref="Save{T}(string, IEnumerable{T}, out string)"/> 相同，但用调用方给的序列化选项。</summary>
        /// <typeparam name="T">列表元素类型。</typeparam>
        /// <param name="path">文件绝对路径；所在目录会被自动创建。</param>
        /// <param name="items">要写入的内容。</param>
        /// <param name="options">序列化选项；为 null 时用默认选项。</param>
        /// <param name="error">写入失败时的描述，成功时为 null。</param>
        /// <returns>写入是否成功。</returns>
        public static bool Save<T>(string path, IEnumerable<T> items, JsonSerializerOptions options, out string error)
        {
            error = null;

            try
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    error = "保存路径为空";
                    return false;
                }

                // 确保目标目录存在（首次运行时通常还没有）
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                string json = JsonSerializer.Serialize(
                    new List<T>(items ?? Array.Empty<T>()), options ?? SerializerOptions);

                // 写到同目录下的临时文件——必须同目录，跨卷时 File.Replace 会失败
                string tempPath = path + ".tmp";
                File.WriteAllText(tempPath, json);

                // 目标已存在则原子替换，否则直接改名
                if (File.Exists(path))
                    File.Replace(tempPath, path, null);
                else
                    File.Move(tempPath, path);

                return true;
            }
            catch (Exception ex)
            {
                // 落盘失败只影响下次启动的恢复能力，不应中断当前操作
                error = "保存 " + path + " 失败: " + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 原子地把单个对象写入 JSON 文件。
        /// </summary>
        /// <typeparam name="T">对象类型；可以是匿名类型。</typeparam>
        /// <param name="path">文件绝对路径；所在目录会被自动创建。</param>
        /// <param name="value">要写入的对象。</param>
        /// <param name="error">写入失败时的描述，成功时为 null。</param>
        /// <returns>写入是否成功。</returns>
        /// <remarks>
        /// 与 <see cref="Save{T}(string, IEnumerable{T}, out string)"/> 同样先写临时文件再替换。
        /// 设置类文件虽小，截断后果同样是"下次启动读不出来"。
        /// </remarks>
        public static bool SaveObject<T>(string path, T value, out string error)
        {
            error = null;

            try
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    error = "保存路径为空";
                    return false;
                }

                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                string json = JsonSerializer.Serialize(value, SerializerOptions);

                // 同目录临时文件：跨卷时 File.Replace 会失败
                string tempPath = path + ".tmp";
                File.WriteAllText(tempPath, json);

                if (File.Exists(path))
                    File.Replace(tempPath, path, null);
                else
                    File.Move(tempPath, path);

                return true;
            }
            catch (Exception ex)
            {
                error = "保存 " + path + " 失败: " + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 把一份读不出来的配置文件改名存档，腾出原位置。
        /// </summary>
        /// <param name="path">读失败的那个文件。</param>
        /// <returns>存档后的完整路径；文件不存在或改名失败时为 null。</returns>
        /// <remarks>
        /// 配置库读失败时都选择「以空库继续」——配置写坏不该让程序打不开。
        /// 但空库的下一次保存会把原文件整个覆盖掉：现场手改 json 时多敲了一个逗号，
        /// 结果是整份设备 / 变量表被一份空表替换，而日志里只有一行「载入失败」。
        /// <para>
        /// 所以在以空库继续<b>之前</b>先把原文件挪到
        /// <c>原名.bad-yyyyMMdd-HHmmss</c>：原位置空出来给新数据用，
        /// 写坏的那份原样留着，改好后改回原名即可恢复。
        /// </para>
        /// </remarks>
        public static string Quarantine(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    return null;

                string backup = path + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");

                // 同一秒里连着坏两次（例如反复重启）时不覆盖上一份存档
                for (int i = 1; File.Exists(backup); i++)
                    backup = path + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + i;

                File.Move(path, backup);
                return backup;
            }
            catch
            {
                return null;
            }
        }
    }
}
