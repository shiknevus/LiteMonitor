using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Xml.Linq;

namespace LiteMonitor.src.SystemServices
{
    public static class AutoStart
    {
        private const string TaskName = "LiteMonitor_AutoStart";

        private static string Executable => Environment.ProcessPath ?? Application.ExecutablePath;

        public static bool IsEnabled()
        {
            try
            {
                var (code, xml) = Run("/Query", "/TN", TaskName, "/XML");
                if (code != 0 || string.IsNullOrWhiteSpace(xml)) return false;
                var task = XDocument.Parse(xml);
                var command = task.Descendants().FirstOrDefault(x => x.Name.LocalName == "Command")?.Value.Trim().Trim('"');
                var enabled = task.Descendants().FirstOrDefault(x => x.Name.LocalName == "Enabled" &&
                    x.Parent?.Name.LocalName == "Settings")?.Value;
                return string.Equals(command, Executable, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(enabled, "false", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception e)
            {
                Debug.WriteLine(e.Message);
                return false;
            }
        }

        // Called only after a deliberate change in the settings dialog. A
        // portable copy must not delete another installation's startup entry.
        public static void Set(bool enabled)
        {
            if (IsEnabled() == enabled) return;
            string path = Executable;
            if (new Uri(path).IsUnc || new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
                throw new InvalidOperationException("开机启动需要本地目录。");
            if (Path.GetFileName(path).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请直接运行 LiteMonitor.exe 后设置开机启动。");

            string file = Path.Combine(Path.GetTempPath(), $"LiteMonitor_{Guid.NewGuid():N}.xml");
            try
            {
                if (enabled) GetTaskXml(path).Save(file);
                var result = enabled
                    ? Run("/Create", "/TN", TaskName, "/XML", file, "/F")
                    : Run("/Delete", "/TN", TaskName, "/F");
                if (result.Code != 0 || IsEnabled() != enabled)
                    throw new InvalidOperationException($"无法更新开机启动任务，返回码 {result.Code}。");
            }
            finally
            {
                if (enabled && File.Exists(file)) File.Delete(file);
            }
        }

        private static (int Code, string Output) Run(params string[] arguments)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string arg in arguments) info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("无法打开计划任务。");
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(8000))
            {
                process.Kill();
                throw new TimeoutException("计划任务响应超时。");
            }
            Task.WaitAll(output, errors);
            return (process.ExitCode, output.Result);
        }

        private static XDocument GetTaskXml(string exePath)
        {
            string exeDir = Path.GetDirectoryName(exePath)!;
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

            var doc = new XDocument(
                new XDeclaration("1.0", "UTF-16", null),
                new XElement(ns + "Task",
                    new XAttribute("version", "1.2"),
                    new XElement(ns + "RegistrationInfo",
                        new XElement(ns + "Description", "LiteMonitor Auto Start")
                    ),
                    new XElement(ns + "Triggers",
                        new XElement(ns + "LogonTrigger",
                            new XElement(ns + "Enabled", "true"),
                            new XElement(ns + "Delay", "PT5S")
                        )
                    ),
                    new XElement(ns + "Principals",
                        new XElement(ns + "Principal",
                            new XAttribute("id", "Author"),
                            new XElement(ns + "LogonType", "InteractiveToken"),
                            new XElement(ns + "RunLevel", "HighestAvailable")
                        )
                    ),
                    new XElement(ns + "Settings",
                        new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                        new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                        new XElement(ns + "StopIfGoingOnBatteries", "false"),
                        new XElement(ns + "AllowHardTerminate", "true"),
                        new XElement(ns + "StartWhenAvailable", "false"),
                        new XElement(ns + "RunOnlyIfNetworkAvailable", "false"),
                        new XElement(ns + "IdleSettings",
                            new XElement(ns + "StopOnIdleEnd", "true"),
                            new XElement(ns + "RestartOnIdle", "false")
                        ),
                        new XElement(ns + "AllowStartOnDemand", "true"),
                        new XElement(ns + "Enabled", "true"),
                        new XElement(ns + "Hidden", "false"),
                        new XElement(ns + "RunOnlyIfIdle", "false"),
                        new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                        new XElement(ns + "Priority", "7")
                    ),
                    new XElement(ns + "Actions",
                        new XAttribute("Context", "Author"),
                        new XElement(ns + "Exec",
                            new XElement(ns + "Command", exePath),
                            new XElement(ns + "WorkingDirectory", exeDir)
                        )
                    )
                )
            );

            return doc;
        }
    }
}
