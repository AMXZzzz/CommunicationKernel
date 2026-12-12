using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SF.Logging {
    /// <summary>
    /// 全局日志系统（独立 DLL，可被整个解决方案引用）
    /// </summary>
    public static class LogHelper {
        // ==================== 配置 ====================
        public static LogLevel MinLevel { get; set; } = LogLevel.Debug;
        public static bool EnableFileLog { get; set; } = true;
        public static bool EnableUiLog { get; set; } = true;
        public static int KeepDays { get; set; } = 15;
        public static string LogDirectory { get; set; } = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");

        // ==================== 内部状态 ====================
        private static readonly object _fileLock = new object();
        private static readonly ConcurrentQueue<LogEntry> _queue = new ConcurrentQueue<LogEntry>();
        private static readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private static volatile bool _isRunning = false;
        private static Task _workerTask;

        /// <summary>
        /// UI 日志事件（主窗体订阅此事件显示日志）
        /// </summary>
        public static event Action<LogEntry> OnLogReceived;

        // ==================== 初始化 / 关闭 ====================
        public static void Initialize () {
            if (_isRunning) return;

            if (!Directory.Exists(LogDirectory))
                Directory.CreateDirectory(LogDirectory);

            _isRunning = true;
            _workerTask = Task.Factory.StartNew(ProcessQueue, TaskCreationOptions.LongRunning);

            Info("日志系统已启动");
        }

        public static void Shutdown () {
            if (!_isRunning) return;
            _isRunning = false;
            _signal.Set();
            try { _workerTask?.Wait(2000); } catch { }
        }

        // ==================== 公开 API ====================
        public static void Debug (string message) => Write(LogLevel.Debug, message);
        public static void Info (string message) => Write(LogLevel.Info, message);
        public static void Warning (string message) => Write(LogLevel.Warning, message);
        public static void Error (string message) => Write(LogLevel.Error, message);
        public static void Error (string message, Exception ex) => Write(LogLevel.Error, message, ex);
        public static void Fatal (string message) => Write(LogLevel.Fatal, message);
        public static void Fatal (string message, Exception ex) => Write(LogLevel.Fatal, message, ex);

        // ==================== 核心写入 ====================
        private static void Write (LogLevel level, string message, Exception ex = null) {
            if (level < MinLevel) return;

            var entry = new LogEntry {
                Time = DateTime.Now,
                Level = level,
                Message = message,
                Exception = ex,
                ThreadId = Thread.CurrentThread.ManagedThreadId
            };

            // Visual Studio 输出窗口
            System.Diagnostics.Debug.WriteLine(entry.ToString());

            // 异步写入文件
            _queue.Enqueue(entry);
            _signal.Set();

            // 通知 UI
            if (EnableUiLog) {
                try { OnLogReceived?.Invoke(entry); } catch { }
            }
        }

        private static void ProcessQueue () {
            while (_isRunning || !_queue.IsEmpty) {
                _signal.WaitOne(500);

                while (_queue.TryDequeue(out var entry)) {
                    if (EnableFileLog)
                        WriteToFile(entry);
                }
            }
        }

        private static void WriteToFile (LogEntry entry) {
            try {
                string fileName = $"Log_{DateTime.Now:yyyy-MM-dd}.txt";
                string fullPath = Path.Combine(LogDirectory, fileName);

                lock (_fileLock) {
                    File.AppendAllText(fullPath, entry.ToString() + Environment.NewLine, Encoding.UTF8);
                }

                // 简单清理旧日志
                if (DateTime.Now.Minute == 0 && DateTime.Now.Second < 5)
                    CleanOldLogs();
            } catch { }
        }

        private static void CleanOldLogs () {
            try {
                var files = Directory.GetFiles(LogDirectory, "Log_*.txt");
                var expire = DateTime.Now.AddDays(-KeepDays);

                foreach (var file in files) {
                    var fi = new FileInfo(file);
                    if (fi.CreationTime < expire)
                        fi.Delete();
                }
            } catch { }
        }
    }

    public enum LogLevel {
        Debug = 0,
        Info = 1,
        Warning = 2,
        Error = 3,
        Fatal = 4
    }

    public class LogEntry {
        public DateTime Time { get; set; }
        public LogLevel Level { get; set; }
        public string Message { get; set; }
        public Exception Exception { get; set; }
        public int ThreadId { get; set; }

        public override string ToString () {
            var sb = new StringBuilder();
            sb.Append($"[{Time:yyyy-MM-dd HH:mm:ss.fff}] ");
            sb.Append($"[{Level.ToString().ToUpper().PadRight(7)}] ");
            sb.Append($"[T{ThreadId:D2}] ");
            sb.Append(Message);

            if (Exception != null) {
                sb.AppendLine();
                sb.Append($"    Exception: {Exception.GetType().Name} - {Exception.Message}");
                if (!string.IsNullOrEmpty(Exception.StackTrace)) {
                    sb.AppendLine();
                    sb.Append($"    StackTrace: {Exception.StackTrace}");
                }
            }
            return sb.ToString();
        }

        public string LevelColor {
            get {
                switch (Level) {
                    case LogLevel.Debug: return "Gray";
                    case LogLevel.Info: return "Black";
                    case LogLevel.Warning: return "DarkOrange";
                    case LogLevel.Error:
                    case LogLevel.Fatal: return "Red";
                    default: return "Black";
                }
            }
        }
    }
}