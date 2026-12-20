using System;
using System.Threading.Tasks;
using Windows.Storage;

namespace aos_clipboard
{
    /// <summary>
    /// Diagnostic log for the Capture button (UTF-8).
    /// Every line is appended to LocalState\aos_clipboard_capture.log, which is
    /// always writable for the app and exists on every UWP device (including
    /// WCOS / Factory OS). A best-effort copy is also appended to
    /// Documents\aos_clipboard_capture.log when the Documents library is
    /// available. Logging never throws into the capture flow.
    /// </summary>
    internal static class CaptureLog
    {
        public const string LogFileName = "aos_clipboard_capture.log";

        private static readonly object Sync = new object();
        private static Task _tail = Task.CompletedTask;

        /// <summary>Error from the last LocalState write, or null when it succeeded.</summary>
        public static string LastError { get; private set; }

        /// <summary>Full path of the LocalState log, once a line has been written.</summary>
        public static string LocalLogPath { get; private set; }

        /// <summary>Full path of the Documents mirror, once a line has been written there.</summary>
        public static string DocumentsLogPath { get; private set; }

        public static Task WriteAsync(string message)
        {
            string line = string.Format("[{0:yyyy-MM-dd HH:mm:ss.fff}] {1}", DateTime.Now, message);
            lock (Sync)
            {
                Task previous = _tail;
                _tail = AppendAfterAsync(previous, line);
                return _tail;
            }
        }

        public static void Write(string message)
        {
            WriteAsync(message);
        }

        /// <summary>Waits until every line written so far has been appended to the file.</summary>
        public static async Task FlushAsync()
        {
            Task pending;
            lock (Sync)
            {
                pending = _tail;
            }

            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // AppendAfterAsync handles its own errors.
            }
        }

        private static async Task AppendAfterAsync(Task previous, string line)
        {
            try
            {
                await previous.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            string localError = null;

            // Primary: the app's own LocalState folder. This needs no extra
            // capability and is the most reliable place on WCOS devices.
            try
            {
                StorageFolder local = ApplicationData.Current.LocalFolder;
                StorageFile file = await local.CreateFileAsync(
                    LogFileName, CreationCollisionOption.OpenIfExists);
                await FileIO.AppendTextAsync(file, line + "\r\n");
                LocalLogPath = local.Path + "\\" + LogFileName;
            }
            catch (Exception ex)
            {
                localError = ex.GetType().Name + ": " + ex.Message;
            }

            // Secondary: mirror into Documents so the log is still easy to find
            // on desktop builds. Failure here is ignored.
            try
            {
                StorageFolder docs = KnownFolders.DocumentsLibrary;
                StorageFile file = await docs.CreateFileAsync(
                    LogFileName, CreationCollisionOption.OpenIfExists);
                await FileIO.AppendTextAsync(file, line + "\r\n");
                DocumentsLogPath = docs.Path + "\\" + LogFileName;
            }
            catch (Exception)
            {
            }

            LastError = localError;
        }
    }
}
