/*---------------------------------------------------------------------------------------------
 *  Copyright (c) Wilderness Labs. All rights reserved.
 *  Licensed under the MIT License. See License.txt in the project root for license information.
 *--------------------------------------------------------------------------------------------*/
using System;
using System.IO;

namespace Meadow.Debugging.DAP.Utilities
{
    /// <summary>
    /// Provides logging functionality for the DAP debug adapter.
    /// </summary>
    public static class DapLogger
    {
        private static TextWriter? _logFile;
        private static string? _logFilePath;
        private static readonly object _lock = new object();

        /// <summary>
        /// Gets or sets the log file path. When set, logs are written to this file.
        /// </summary>
        public static string? LogFilePath
        {
            get => _logFilePath;
            set
            {
                lock (_lock)
                {
                    _logFilePath = value;
                    if (_logFile != null)
                    {
                        _logFile.Flush();
                        _logFile.Close();
                        _logFile = null;
                    }
                }
            }
        }

        /// <summary>
        /// Picks a new, time-stamped log file in <paramref name="directory"/> (environment variables such as
        /// %LOCALAPPDATA% are expanded, the folder is created) and deletes the oldest adapter logs so that at
        /// most <paramref name="keep"/> remain, this one included. Lets an IDE that cannot choose a unique file
        /// name per session still get one log per session without the folder growing without limit.
        /// </summary>
        public static string CreateSessionLogPath(string directory, int keep = 10)
        {
            var folder = Environment.ExpandEnvironmentVariables(directory.Trim().Trim('"'));
            Directory.CreateDirectory(folder);

            try
            {
                var old = Directory.GetFiles(folder, "meadow-adapter-*.log");
                Array.Sort(old, StringComparer.Ordinal);
                for (var i = 0; i < old.Length - (keep - 1); i++)
                {
                    try { File.Delete(old[i]); } catch { /* in use or already gone */ }
                }
            }
            catch
            {
                // pruning is a courtesy: never stop a session over it
            }

            var stamp = DateTime.Now.ToString("yyyy-MM-ddTHH-mm-ss-fff");
            return Path.Combine(folder, $"meadow-adapter-{stamp}.log");
        }

        /// <summary>
        /// Log a message if the predicate is true.
        /// </summary>
        public static void Log(bool predicate, string format, params object[] data)
        {
            if (predicate)
            {
                Log(format, data);
            }
        }

        /// <summary>
        /// Log a message.
        /// </summary>
        public static void Log(string format, params object[] data)
        {
            try
            {
                Console.Error.WriteLine(format, data);

                lock (_lock)
                {
                    if (_logFilePath != null)
                    {
                        if (_logFile == null)
                        {
                            var directory = Path.GetDirectoryName(_logFilePath);
                            if (!string.IsNullOrEmpty(directory))
                            {
                                Directory.CreateDirectory(directory);
                            }

                            // append: the log is reopened if something logs after Close (the process exit line),
                            // and that must not wipe what was already written
                            _logFile = new StreamWriter(_logFilePath, append: true);
                        }

                        string msg = string.Format(format, data);
                        _logFile.WriteLine(string.Format("{0} {1}", DateTime.UtcNow.ToLongTimeString(), msg));
                        _logFile.Flush();
                    }
                }
            }
            catch (Exception ex)
            {
                if (_logFilePath != null)
                {
                    try
                    {
                        File.WriteAllText(_logFilePath + ".err", ex.ToString());
                    }
                    catch
                    {
                        // Ignore errors writing error log
                    }
                }
            }
        }

        /// <summary>
        /// Close the log file if open.
        /// </summary>
        public static void Close()
        {
            lock (_lock)
            {
                if (_logFile != null)
                {
                    _logFile.Flush();
                    _logFile.Close();
                    _logFile = null;
                }
            }
        }
    }
}
