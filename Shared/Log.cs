using System;
using VRage.Utils;

namespace MMusic
{
    internal static class Log
    {
        public static void Info(string msg) => MyLog.Default.WriteLineAndConsole("[MMusic] " + msg);
        public static void Error(string msg, Exception ex = null) =>
            MyLog.Default.WriteLineAndConsole("[MMusic] ERROR " + msg + (ex != null ? ": " + ex : ""));
    }
}
