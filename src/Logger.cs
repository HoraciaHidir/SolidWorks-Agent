using System;
using System.IO;
using System.Text;

namespace SolidWorksMcp
{
    public static class Logger
    {
        private static readonly object LockObj = new object();
        private static string _logFilePath;

        public static void Initialize(string baseDir)
        {
            try
            {
                string logDir = Path.Combine(baseDir, "logs");
                if (!Directory.Exists(logDir))
                {
                    Directory.Exists(logDir);
                    Directory.CreateDirectory(logDir);
                }
                _logFilePath = Path.Combine(logDir, "solidworks-mcp.log");
            }
            catch
            {
                // Fallback if log directory cannot be created
                _logFilePath = null;
            }
        }

        public static void Info(string message)
        {
            Write("INFO", message);
        }

        public static void Warn(string message)
        {
            Write("WARN", message);
        }

        public static void Error(string message, Exception ex = null)
        {
            string full = ex != null
                ? string.Format("{0} | Exception: {1}: {2}\n{3}", message, ex.GetType().Name, ex.Message, ex.StackTrace)
                : message;
            Write("ERROR", full);
        }

        private static void Write(string level, string message)
        {
            string line = string.Format("[{0:yyyy-MM-dd HH:mm:ss.fff}] [{1}] {2}", DateTime.Now, level, message);
            lock (LockObj)
            {
                try
                {
                    Console.Error.WriteLine(line);
                    Console.Error.Flush();
                }
                catch
                {
                }

                if (!string.IsNullOrEmpty(_logFilePath))
                {
                    try
                    {
                        File.AppendAllText(_logFilePath, line + Environment.NewLine, Encoding.UTF8);
                    }
                    catch
                    {
                    }
                }
            }
        }
    }
}
