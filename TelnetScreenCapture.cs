using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;
using Windows.System.Profile;

namespace aos_clipboard
{
    /// <summary>
    /// Captures the screen by driving the system ScreenCapture.exe through the
    /// local telnet server, the same way Andromeda Settings does, and keeps
    /// the resulting JPEG in Documents\pic:
    ///
    ///   ScreenCapture.exe "&lt;Documents&gt;\pic\wp_ss_xxx.jpg" &gt; "&lt;Documents&gt;\pic\cmdstring_xxx.txt"
    ///
    /// ScreenCapture.exe (System32) is a console app that uses DXGI Desktop
    /// Duplication plus WIC to write the primary display to an image file.
    /// This class only sends the command and reads the result back.
    /// </summary>
    internal static class TelnetScreenCapture
    {
        private const string TelnetHost = "127.0.0.1";
        private const int TelnetPort = 23;
        private const int ConnectTimeoutMs = 5000;

        // Andromeda Settings' TelnetClient.Send() waits 3 s after writing a
        // command before returning; we do the same before polling for output.
        private const int SendRateMs = 3000;
        private const int OutputTimeoutMs = 15000;
        private const int PollIntervalMs = 250;
        // telnetd sends the cmd.exe prompt only after the session is ready.
        // Writing the command before that point can make it get echoed but
        // never executed, so wait for the prompt first.
        private const int PromptTimeoutMs = 5000;

        // Messages printed by ScreenCapture.exe on failure, plus typical cmd.exe
        // errors (the "Duplicaiton" typo is in the original binary).
        private static readonly string[] FailureMarkers = new string[]
        {
            "Failed to acquire frame",
            "Failed to acquire Desktop Resource",
            "Failed to get Desktop Duplicaiton Interface",
            "Failed to get Desktop Duplication Interface",
            "Failed to init DX",
            "Output folder doesn't exist",
            "No adapter found",
            "Didn't find any output",
            "Cannot get the IDXGIOutput1 interface",
            "not recognized",
            "Access is denied",
            "不是内部或外部命令"
        };

        /// <summary>
        /// Sends ScreenCapture.exe through telnet and returns the image bytes it
        /// wrote (this Windows build's ScreenCapture.exe actually emits JPEG).
        /// Throws with a descriptive message on any failure.
        /// </summary>
        public static async Task<byte[]> CaptureAsync(int delaySeconds)
        {
            if (delaySeconds < 0)
            {
                delaySeconds = 0;
            }
            int outputTimeoutMs = OutputTimeoutMs + delaySeconds * 1000;
            var total = Stopwatch.StartNew();
            // telnetd runs cmd.exe/ScreenCapture.exe as SYSTEM, which is denied
            // write access to our AppContainer LocalState folder. The Documents
            // library (documentsLibrary capability) is writable by both SYSTEM
            // and this app, and its path is short enough for telnetd's input line.
            string workPath = await ResolveWorkFolderAsync();
            // Keep every capture: write it into Documents\pic instead of the
            // Documents root, and leave the image there after reading it.
            StorageFolder workFolder;
            try
            {
                workFolder = await KnownFolders.DocumentsLibrary.CreateFolderAsync(
                    "pic", CreationCollisionOption.OpenIfExists);
            }
            catch (Exception ex)
            {
                CaptureLog.Write("TelnetCapture: create pic folder failed: " + Describe(ex));
                throw new InvalidOperationException("无法在文档库中创建 pic 文件夹：" + ex.Message, ex);
            }
            string picFolderPath = workFolder.Path ?? string.Empty;
            CaptureLog.Write("TelnetCapture: picFolder.Path=[" + picFolderPath + "]");
            if (picFolderPath.Length > 0)
            {
                workPath = picFolderPath;
            }
            else
            {
                workPath = Path.Combine(workPath, "pic");
            }
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            string outputName = "wp_ss_" + stamp + ".jpg";
            // Unique too: a previous timed-out run may still have its cmd.exe
            // holding the old redirection file open.
            string cmdName = "cmdstring_" + stamp + ".txt";
            string outputPath = Path.Combine(workPath, outputName);
            string cmdPath = Path.Combine(workPath, cmdName);
            CaptureLog.Write("==== TelnetCapture: begin ====");
            CaptureLog.Write("TelnetCapture: OS=" + GetOsDescription());
            CaptureLog.Write("TelnetCapture: package=" + GetPackageFullName());
            CaptureLog.Write("TelnetCapture: workFolder=" + workPath);
            CaptureLog.Write("TelnetCapture: delay=" + delaySeconds + "s");
            CaptureLog.Write("TelnetCapture: log(LocalState)=" + (CaptureLog.LocalLogPath ?? "<pending>"));

            await TryDeleteFileAsync(workFolder, outputName, "old output");
            await TryDeleteFileAsync(workFolder, cmdName, "old cmdstring");

            // Same shape as Andromeda Settings.TakeScreenshot; 2>&1 also captures
            // cmd.exe / ScreenCapture.exe error text into cmdstring.txt.
            // For a delayed capture, cmd.exe waits first (ping with N+1 echoes
            // takes about N seconds), then starts ScreenCapture.exe. The delay
            // therefore keeps running inside the SYSTEM cmd.exe process even if
            // this app is moved to the background.
            string delayPrefix = "";
            if (delaySeconds > 0)
            {
                delayPrefix = "ping -n " + (delaySeconds + 1) + " 127.0.0.1 >nul & ";
            }
            string command = delayPrefix + "ScreenCapture.exe \"" + outputPath + "\" > \"" + cmdPath + "\" 2>&1";
            CaptureLog.Write("TelnetCapture: command=" + command);

            using (var client = new TcpClient())
            {
                CaptureLog.Write("TelnetCapture: connecting " + TelnetHost + ":" + TelnetPort);
                Task connectTask = client.ConnectAsync(TelnetHost, TelnetPort);
                Task finished = await Task.WhenAny(connectTask, Task.Delay(ConnectTimeoutMs));
                if (finished != connectTask)
                {
                    CaptureLog.Write("TelnetCapture: connect TIMEOUT after " + ConnectTimeoutMs + " ms");
                    throw new TimeoutException(
                        "连接本机 telnet 服务 (127.0.0.1:23) 超时。请确认目标机 telnet 服务已启动。");
                }

                try
                {
                    await connectTask;
                }
                catch (Exception ex)
                {
                    CaptureLog.Write("TelnetCapture: connect FAILED: " + Describe(ex));
                    throw new InvalidOperationException(
                        "无法连接本机 telnet 服务 (127.0.0.1:23)：" + ex.Message, ex);
                }

                CaptureLog.Write("TelnetCapture: connected, elapsed=" + total.ElapsedMilliseconds + " ms");

                NetworkStream stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true);
                var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, true);
                writer.AutoFlush = true;
                writer.NewLine = "\r\n";

                var promptReady = new TaskCompletionSource<bool>();
                Task readLoop = ReadTelnetOutputAsync(reader, promptReady);
                try
                {
                    Task readyWait = await Task.WhenAny(promptReady.Task, Task.Delay(PromptTimeoutMs));
                    if (readyWait == promptReady.Task && promptReady.Task.Result)
                    {
                        CaptureLog.Write("TelnetCapture: prompt ready, elapsed=" + total.ElapsedMilliseconds + " ms");
                        await Task.Delay(100);
                    }
                    else
                    {
                        CaptureLog.Write("TelnetCapture: prompt wait ended without prompt, elapsed=" + total.ElapsedMilliseconds + " ms");
                    }
                    await writer.WriteLineAsync(command);
                    CaptureLog.Write("TelnetCapture: command written, waiting " + SendRateMs + " ms");
                    await Task.Delay(SendRateMs);

                    string lastLoggedCmd = null;
                    long lastLoggedSize = -2;
                    bool success = false;
                    var poll = Stopwatch.StartNew();

                    // Check once more even if the timeout has already elapsed:
                    // when the app was suspended in the background, the SYSTEM
                    // cmd.exe may have finished the capture while we were
                    // paused, so the file can already be waiting on resume.
                    while (true)
                    {
                        string currentCmd = await TryReadAllTextAsync(workFolder, cmdName);
                        if (currentCmd != null && currentCmd != lastLoggedCmd)
                        {
                            lastLoggedCmd = currentCmd;
                            CaptureLog.Write("TelnetCapture: cmdstring.txt=[" + Printable(currentCmd) + "]");
                        }

                        if (!string.IsNullOrEmpty(currentCmd))
                        {
                            string marker = FindFailureMarker(currentCmd);
                            if (marker != null)
                            {
                                CaptureLog.Write("TelnetCapture: ScreenCapture.exe reported failure (marker: " +
                                                 marker + "), elapsed=" + total.ElapsedMilliseconds + " ms");
                                throw new InvalidOperationException(
                                    "ScreenCapture.exe 执行失败：" + Printable(currentCmd).Trim());
                            }
                        }

                        long size = await TryGetFileLengthAsync(workFolder, outputName);
                        if (size != lastLoggedSize)
                        {
                            lastLoggedSize = size;
                            CaptureLog.Write("TelnetCapture: output exists=" + (size >= 0) +
                                             ", length=" + size + ", poll=" + poll.ElapsedMilliseconds + " ms");
                        }

                        if (size > 0)
                        {
                            // Let the encoder finish, then require a stable size.
                            await Task.Delay(200);
                            long size2 = await TryGetFileLengthAsync(workFolder, outputName);
                            if (size2 == size && size2 > 0)
                            {
                                CaptureLog.Write("TelnetCapture: output ready, " + size2 + " bytes, poll=" +
                                                 poll.ElapsedMilliseconds + " ms");
                                success = true;
                                break;
                            }
                        }

                        if (poll.ElapsedMilliseconds >= outputTimeoutMs)
                        {
                            break;
                        }
                        await Task.Delay(PollIntervalMs);
                    }

                    if (!success)
                    {
                        string cmdAtTimeout = await TryReadAllTextAsync(workFolder, cmdName);
                        long sizeAtTimeout = await TryGetFileLengthAsync(workFolder, outputName);
                        CaptureLog.Write("TelnetCapture: TIMEOUT after " + outputTimeoutMs +
                                         " ms; cmdstring exists=" + (cmdAtTimeout != null) +
                                         ", output length=" + sizeAtTimeout);
                        throw new TimeoutException(
                            "等待 ScreenCapture.exe 输出超时（" + outputTimeoutMs + " ms）。cmdstring.txt=[" +
                            Printable(cmdAtTimeout ?? "<不存在>") + "]");
                    }

                    byte[] data = await ReadFileBytesAsync(workFolder, outputName);
                    CaptureLog.Write("TelnetCapture: read " + data.Length + " bytes from " + outputPath);
                    // Keep the captured image in Documents\pic. Only the
                    // redirection output is temporary.
                    CaptureLog.Write("TelnetCapture: saved screenshot=" + outputPath);
                    await TryDeleteFileAsync(workFolder, cmdName, "temp cmdstring after read");
                    if (data.Length == 0)
                    {
                        throw new InvalidOperationException("截图文件为空");
                    }

                    bool isJpeg = data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;
                    bool isPng = data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 &&
                                 data[2] == 0x4E && data[3] == 0x47;
                    if (isJpeg)
                    {
                        CaptureLog.Write("TelnetCapture: JPEG signature OK");
                    }
                    else if (isPng)
                    {
                        CaptureLog.Write("TelnetCapture: PNG signature OK");
                    }
                    else
                    {
                        CaptureLog.Write("TelnetCapture: WARNING unknown image signature: " +
                                         BitConverter.ToString(data, 0, Math.Min(16, data.Length)));
                    }

                    CaptureLog.Write("TelnetCapture: success, total=" + total.ElapsedMilliseconds + " ms");
                    return data;
                }
                finally
                {
                    try { writer.Dispose(); } catch (Exception) { }
                    try { client.Dispose(); } catch (Exception) { }
                    try { await Task.WhenAny(readLoop, Task.Delay(500)); } catch (Exception) { }
                    try { reader.Dispose(); } catch (Exception) { }
                }
            }
        }

        /// <summary>
        /// Finds the real filesystem path of the Documents library. On this
        /// WCOS build KnownFolders.DocumentsLibrary is a virtual library whose
        /// StorageFolder.Path is empty, so a relative path would resolve to
        /// telnetd's own directory (C:\windows\system32) instead. Try the
        /// folder path, then the path of a probe file, then derive the profile
        /// Documents folder from our LocalState path.
        /// </summary>
        private static async Task<string> ResolveWorkFolderAsync()
        {
            StorageFolder docs = KnownFolders.DocumentsLibrary;
            string folderPath = docs.Path ?? string.Empty;
            CaptureLog.Write("TelnetCapture: DocumentsLibrary.Path=[" + folderPath + "]");
            if (folderPath.Length > 0)
            {
                return folderPath;
            }

            try
            {
                StorageFile probe = await docs.CreateFileAsync(
                    "aos_clipboard_probe.tmp", CreationCollisionOption.OpenIfExists);
                string probePath = probe.Path ?? string.Empty;
                CaptureLog.Write("TelnetCapture: Documents probe.Path=[" + probePath + "]");
                if (probePath.Length > 0)
                {
                    string probeDir = Path.GetDirectoryName(probePath);
                    if (!string.IsNullOrEmpty(probeDir))
                    {
                        return probeDir;
                    }
                }
            }
            catch (Exception ex)
            {
                CaptureLog.Write("TelnetCapture: Documents probe failed: " + ex.GetType().Name + ": " + ex.Message);
            }

            try
            {
                string localPath = ApplicationData.Current.LocalFolder.Path;
                CaptureLog.Write("TelnetCapture: LocalFolder.Path=[" + localPath + "]");
                var dir = new DirectoryInfo(localPath);
                for (int i = 0; i < 5 && dir != null; i++)
                {
                    dir = dir.Parent;
                }
                if (dir != null)
                {
                    string candidate = Path.Combine(dir.FullName, "Documents");
                    CaptureLog.Write("TelnetCapture: derived Documents path=[" + candidate +
                                     "], exists=" + Directory.Exists(candidate));
                    if (Directory.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
            catch (Exception ex)
            {
                CaptureLog.Write("TelnetCapture: derive Documents path failed: " + ex.GetType().Name + ": " + ex.Message);
            }

            CaptureLog.Write("TelnetCapture: using fallback Documents path");
            return @"C:\Data\Users\DefaultUser\Documents";
        }

        private static async Task ReadTelnetOutputAsync(StreamReader reader, TaskCompletionSource<bool> promptReady)
        {
            var line = new StringBuilder();
            var recent = new StringBuilder();
            try
            {
                var buffer = new char[256];
                while (true)
                {
                    int count = await reader.ReadAsync(buffer, 0, buffer.Length);
                    if (count == 0)
                    {
                        CaptureLog.Write("TelnetCapture: telnet<- <connection closed>");
                        break;
                    }
                    for (int i = 0; i < count; i++)
                    {
                        char c = buffer[i];
                        if (c == '\n')
                        {
                            string text = line.ToString().TrimEnd('\r');
                            line.Clear();
                            CaptureLog.Write("TelnetCapture: telnet<- " + Printable(text));
                        }
                        else if (c != '\r' && line.Length < 4000)
                        {
                            line.Append(c);
                        }
                        recent.Append(c);
                    }
                    if (recent.Length > 512)
                    {
                        recent.Remove(0, recent.Length - 512);
                    }
                    string tail = recent.ToString();
                    if (tail.IndexOf("Microsoft Windows", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        (tail.EndsWith(">", StringComparison.Ordinal) ||
                         tail.IndexOf("C:\\windows\\system32>", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        promptReady.TrySetResult(true);
                    }
                }
            }
            catch (Exception ex)
            {
                CaptureLog.Write("TelnetCapture: telnet reader stopped: " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                promptReady.TrySetResult(false);
            }
        }

        private static async Task<StorageFile> TryGetFileAsync(StorageFolder folder, string name)
        {
            try
            {
                return await folder.TryGetItemAsync(name) as StorageFile;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static async Task<byte[]> ReadFileBytesAsync(StorageFolder folder, string name)
        {
            StorageFile file = await TryGetFileAsync(folder, name);
            if (file == null)
            {
                return new byte[0];
            }
            using (IRandomAccessStreamWithContentType randomAccess = await file.OpenReadAsync())
            using (Stream input = randomAccess.AsStreamForRead())
            using (var memory = new MemoryStream())
            {
                await input.CopyToAsync(memory);
                return memory.ToArray();
            }
        }

        private static async Task TryDeleteFileAsync(StorageFolder folder, string name, string label)
        {
            try
            {
                StorageFile file = await TryGetFileAsync(folder, name);
                if (file != null)
                {
                    await file.DeleteAsync(StorageDeleteOption.PermanentDelete);
                    CaptureLog.Write("TelnetCapture: deleted " + label + ": " + name);
                }
            }
            catch (Exception ex)
            {
                CaptureLog.Write("TelnetCapture: delete " + label + " failed: " + Describe(ex));
            }
        }

        private static async Task<string> TryReadAllTextAsync(StorageFolder folder, string name)
        {
            try
            {
                StorageFile file = await TryGetFileAsync(folder, name);
                if (file == null)
                {
                    return null;
                }
                return await FileIO.ReadTextAsync(file);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static async Task<long> TryGetFileLengthAsync(StorageFolder folder, string name)
        {
            try
            {
                StorageFile file = await TryGetFileAsync(folder, name);
                if (file == null)
                {
                    return -1;
                }
                BasicProperties properties = await file.GetBasicPropertiesAsync();
                return (long)properties.Size;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private static string FindFailureMarker(string text)
        {
            foreach (string marker in FailureMarkers)
            {
                if (text.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return marker;
                }
            }
            return null;
        }

        private static string Printable(string text)
        {
            if (text == null)
            {
                return "<null>";
            }
            var sb = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                if (c == '\r') sb.Append("\\r");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\t') sb.Append("\\t");
                else if (char.IsControl(c)) sb.Append('?');
                else sb.Append(c);
            }
            if (sb.Length > 1500)
            {
                return sb.ToString(0, 1500) + "...<truncated>";
            }
            return sb.ToString();
        }

        private static string Describe(Exception ex)
        {
            var socket = ex as SocketException;
            string extra = socket != null ? " SocketErrorCode=" + socket.SocketErrorCode : "";
            return ex.GetType().FullName + " HRESULT=0x" + ex.HResult.ToString("X8") + extra +
                   ": " + ex.Message;
        }

        private static string GetOsDescription()
        {
            try
            {
                string family = AnalyticsInfo.VersionInfo.DeviceFamily;
                string raw = AnalyticsInfo.VersionInfo.DeviceFamilyVersion;
                string decoded = "";
                ulong v;
                if (ulong.TryParse(raw, out v))
                {
                    decoded = string.Format(" (version {0}.{1}.{2}.{3})",
                        (v >> 48) & 0xFFFF, (v >> 32) & 0xFFFF, (v >> 16) & 0xFFFF, v & 0xFFFF);
                }
                return family + " DeviceFamilyVersion=" + raw + decoded;
            }
            catch (Exception ex)
            {
                return "<unavailable: " + ex.Message + ">";
            }
        }

        private static string GetPackageFullName()
        {
            try
            {
                return Package.Current.Id.FullName;
            }
            catch (Exception ex)
            {
                return "<unavailable: " + ex.Message + ">";
            }
        }
    }
}
