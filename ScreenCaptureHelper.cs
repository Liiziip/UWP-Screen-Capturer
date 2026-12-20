using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Security.Authorization.AppCapabilityAccess;
using Windows.Storage.Streams;

namespace aos_clipboard
{
    /// <summary>
    /// Captures the primary display directly with Windows.Graphics.Capture
    /// (no picker, no system screenshot app) and returns the frame as PNG bytes.
    /// Every step is logged to Documents\aos_clipboard_capture.log.
    /// </summary>
    internal static class ScreenCaptureHelper
    {
        private const uint MONITOR_DEFAULTTOPRIMARY = 0x00000001;
        private static readonly Guid GraphicsCaptureItemIid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [ComImport]
        [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IGraphicsCaptureItemInterop
        {
            IntPtr CreateForWindow([In] IntPtr window, [In] ref Guid iid);
            IntPtr CreateForMonitor([In] IntPtr monitor, [In] ref Guid iid);
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("d3d11.dll", EntryPoint = "D3D11CreateDevice", SetLastError = true)]
        private static extern int D3D11CreateDevice(
            IntPtr pAdapter,
            int driverType,
            IntPtr software,
            uint flags,
            IntPtr pFeatureLevels,
            uint featureLevels,
            uint sdkVersion,
            out IntPtr ppDevice,
            out int pFeatureLevel,
            out IntPtr ppImmediateContext);

        [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", SetLastError = true)]
        private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

        /// <summary>
        /// Grabs one frame of the primary monitor and encodes it as PNG.
        /// </summary>
        public static async Task<byte[]> CapturePrimaryScreenPngAsync()
        {
            CaptureLog.Write("==== Capture started ====");
            CaptureLog.Write("OS: " + DescribeOs());
            CaptureLog.Write("Process: pointerSize=" + (IntPtr.Size * 8));

            try
            {
                bool supported = GraphicsCaptureSession.IsSupported();
                CaptureLog.Write("GraphicsCaptureSession.IsSupported() = " + supported);
                if (!supported)
                {
                    throw new NotSupportedException("当前系统不支持屏幕捕获。");
                }

                bool accessAllowed = await RequestProgrammaticAccessAsync();
                CaptureLog.Write("Programmatic capture access allowed = " + accessAllowed);
                if (!accessAllowed)
                {
                    throw new UnauthorizedAccessException(
                        "未获得程序化屏幕捕获权限。请确认系统设置允许应用截屏，然后重试。");
                }

                IntPtr hMonitor = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);
                CaptureLog.Write("MonitorFromPoint(0,0, DEFAULTTOPRIMARY) -> HMONITOR=0x" + hMonitor.ToString("X"));
                if (hMonitor == IntPtr.Zero)
                {
                    throw new InvalidOperationException("找不到主显示器。");
                }

                GraphicsCaptureItem item = CreateItemForMonitor(hMonitor);
                if (item == null)
                {
                    throw new InvalidOperationException("无法创建屏幕捕获项。");
                }
                CaptureLog.Write("GraphicsCaptureItem created. Size=" + item.Size.Width + "x" + item.Size.Height);

                IDirect3DDevice device = CreateD3DDevice();
                CaptureLog.Write("IDirect3DDevice created: " + device.GetType().FullName);

                Direct3D11CaptureFramePool framePool = null;
                GraphicsCaptureSession session = null;
                var frameArrived = new TaskCompletionSource<Direct3D11CaptureFrame>();
                try
                {
                    CaptureLog.Write("Calling Direct3D11CaptureFramePool.CreateFreeThreaded(pixelFormat=" +
                                     DirectXPixelFormat.B8G8R8A8UIntNormalized + ", numberOfBuffers=2, size=" +
                                     item.Size.Width + "x" + item.Size.Height + ")");
                    framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                        device,
                        DirectXPixelFormat.B8G8R8A8UIntNormalized,
                        2,
                        item.Size);
                    CaptureLog.Write("FramePool created");

                    framePool.FrameArrived += (sender, args) =>
                    {
                        Direct3D11CaptureFrame frame = sender.TryGetNextFrame();
                        if (frame == null)
                        {
                            CaptureLog.Write("FrameArrived: TryGetNextFrame returned null");
                            return;
                        }

                        CaptureLog.Write("FrameArrived: frame received, ContentSize=" +
                                         frame.ContentSize.Width + "x" + frame.ContentSize.Height);
                        if (!frameArrived.TrySetResult(frame))
                        {
                            CaptureLog.Write("FrameArrived: extra frame ignored");
                            frame.Dispose();
                        }
                    };

                    session = framePool.CreateCaptureSession(item);
                    CaptureLog.Write("GraphicsCaptureSession created");

                    // Leave the mouse pointer out of the screenshot.
                    if (Windows.Foundation.Metadata.ApiInformation.IsPropertyPresent(
                            "Windows.Graphics.Capture.GraphicsCaptureSession", "IsCursorCaptureEnabled"))
                    {
                        session.IsCursorCaptureEnabled = false;
                        CaptureLog.Write("IsCursorCaptureEnabled = false");
                    }

                    session.StartCapture();
                    CaptureLog.Write("StartCapture() called; waiting for first frame (timeout 5000 ms)...");

                    Task completed = await Task.WhenAny(frameArrived.Task, Task.Delay(5000));
                    if (completed != frameArrived.Task)
                    {
                        CaptureLog.Write("Timed out waiting for FrameArrived");
                        if (frameArrived.Task.IsCompleted)
                        {
                            frameArrived.Task.Result.Dispose();
                        }
                        throw new TimeoutException("等待屏幕画面超时。");
                    }

                    Direct3D11CaptureFrame capturedFrame = await frameArrived.Task;
                    using (capturedFrame)
                    using (SoftwareBitmap softwareBitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(
                               capturedFrame.Surface, BitmapAlphaMode.Ignore))
                    {
                        CaptureLog.Write("SoftwareBitmap copied: " + softwareBitmap.PixelWidth + "x" +
                                         softwareBitmap.PixelHeight + ", format=" + softwareBitmap.BitmapPixelFormat +
                                         ", alpha=" + softwareBitmap.BitmapAlphaMode);
                        byte[] png = await EncodePngAsync(softwareBitmap);
                        CaptureLog.Write("==== Capture succeeded: " + png.Length + " bytes PNG ====");
                        return png;
                    }
                }
                finally
                {
                    if (session != null)
                    {
                        session.Dispose();
                    }
                    if (framePool != null)
                    {
                        framePool.Dispose();
                    }
                    device.Dispose();
                }
            }
            catch (Exception ex)
            {
                CaptureLog.Write("Capture FAILED: " + ex.GetType().FullName +
                                 " HRESULT=0x" + ex.HResult.ToString("X8") + "\r\n" + ex);
                throw;
            }
            finally
            {
                // Make sure the log is on disk before the error dialog appears.
                await CaptureLog.FlushAsync();
            }
        }

        private static string DescribeOs()
        {
            try
            {
                var versionInfo = Windows.System.Profile.AnalyticsInfo.VersionInfo;
                ulong bits = ulong.Parse(versionInfo.DeviceFamilyVersion);
                uint major = (uint)((bits >> 48) & 0xFFFF);
                uint minor = (uint)((bits >> 32) & 0xFFFF);
                uint build = (uint)((bits >> 16) & 0xFFFF);
                uint revision = (uint)(bits & 0xFFFF);
                return versionInfo.DeviceFamily + " " + major + "." + minor + "." + build + "." + revision;
            }
            catch (Exception ex)
            {
                return "unknown (" + ex.Message + ")";
            }
        }

        /// <summary>
        /// Win11 gates capture without the picker behind the graphicsCaptureProgrammatic
        /// capability AND a successful GraphicsCaptureAccess.RequestAccessAsync call.
        /// That API is newer than this project's 19041 reference, so it is invoked by
        /// reflection; the returned IAsyncOperation&lt;AppCapabilityAccessStatus&gt; can be
        /// awaited with the normal projection.
        /// </summary>
        private static async Task<bool> RequestProgrammaticAccessAsync()
        {
            const string accessTypeName = "Windows.Graphics.Capture.GraphicsCaptureAccess";
            const string kindTypeName = "Windows.Graphics.Capture.GraphicsCaptureAccessKind";

            bool typePresent = Windows.Foundation.Metadata.ApiInformation.IsTypePresent(accessTypeName);
            CaptureLog.Write("ApiInformation.IsTypePresent(GraphicsCaptureAccess) = " + typePresent);
            if (!typePresent)
            {
                // Older systems do not have this gate at all.
                return true;
            }

            try
            {
                Type accessType = ResolveWinRtType(accessTypeName);
                Type kindType = ResolveWinRtType(kindTypeName);
                CaptureLog.Write("Resolved GraphicsCaptureAccess: " + (accessType == null ? "<null>" : accessType.AssemblyQualifiedName));
                CaptureLog.Write("Resolved GraphicsCaptureAccessKind: " + (kindType == null ? "<null>" : kindType.AssemblyQualifiedName));
                if (accessType == null || kindType == null)
                {
                    CaptureLog.Write("Could not resolve the GraphicsCaptureAccess types by reflection.");
                    return false;
                }

                MethodInfo request = accessType.GetMethod("RequestAccessAsync", BindingFlags.Public | BindingFlags.Static);
                if (request == null)
                {
                    CaptureLog.Write("GraphicsCaptureAccess.RequestAccessAsync was not found.");
                    return false;
                }

                // GraphicsCaptureAccessKind.Programmatic == 1.
                object kind = Enum.ToObject(kindType, 1);
                CaptureLog.Write("Calling GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Programmatic)...");
                object operation;
                try
                {
                    operation = request.Invoke(null, new object[] { kind });
                }
                catch (TargetInvocationException tie)
                {
                    Exception inner = tie.InnerException ?? tie;
                    CaptureLog.Write("RequestAccessAsync threw " + inner.GetType().FullName +
                                     " HRESULT=0x" + inner.HResult.ToString("X8") + ": " + inner.Message);
                    throw inner;
                }

                var asyncOperation = operation as IAsyncOperation<AppCapabilityAccessStatus>;
                if (asyncOperation == null)
                {
                    CaptureLog.Write("RequestAccessAsync returned an unexpected object: " +
                                     (operation == null ? "<null>" : operation.GetType().FullName));
                    return false;
                }

                AppCapabilityAccessStatus status = await asyncOperation;
                CaptureLog.Write("RequestAccessAsync(Programmatic) -> " + status);
                return status == AppCapabilityAccessStatus.Allowed;
            }
            catch (Exception ex)
            {
                CaptureLog.Write("RequestProgrammaticAccessAsync failed: " + ex.GetType().FullName +
                                 " HRESULT=0x" + ex.HResult.ToString("X8") + ": " + ex.Message);
                return false;
            }
        }

        private static Type ResolveWinRtType(string fullName)
        {
            const string winRtAssembly = "Windows, Version=255.255.255.255, Culture=neutral, PublicKeyToken=null, ContentType=WindowsRuntime";
            Type type = Type.GetType(fullName + ", " + winRtAssembly, false);
            if (type != null)
            {
                return type;
            }
            return Type.GetType(fullName, false);
        }

        private static GraphicsCaptureItem CreateItemForMonitor(IntPtr hMonitor)
        {
            CaptureLog.Write("Calling WindowsRuntimeMarshal.GetActivationFactory(typeof(GraphicsCaptureItem))...");
            object factory = WindowsRuntimeMarshal.GetActivationFactory(typeof(GraphicsCaptureItem));
            CaptureLog.Write("Activation factory: " + factory.GetType().FullName);

            var interop = (IGraphicsCaptureItemInterop)factory;
            Guid iid = GraphicsCaptureItemIid;
            CaptureLog.Write("Calling IGraphicsCaptureItemInterop.CreateForMonitor(HMONITOR=0x" +
                             hMonitor.ToString("X") + ", IID=" + iid + ")...");

            IntPtr itemPointer;
            try
            {
                itemPointer = interop.CreateForMonitor(hMonitor, ref iid);
            }
            catch (Exception ex)
            {
                CaptureLog.Write("CreateForMonitor threw " + ex.GetType().FullName +
                                 " HRESULT=0x" + ex.HResult.ToString("X8") + ": " + ex.Message);
                throw;
            }

            CaptureLog.Write("CreateForMonitor returned IGraphicsCaptureItem*=0x" + itemPointer.ToString("X"));
            if (itemPointer == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return (GraphicsCaptureItem)Marshal.GetObjectForIUnknown(itemPointer);
            }
            finally
            {
                Marshal.Release(itemPointer);
            }
        }

        private static IDirect3DDevice CreateD3DDevice()
        {
            const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
            const uint D3D11_SDK_VERSION = 7;
            const int D3D_DRIVER_TYPE_HARDWARE = 1;
            const int D3D_DRIVER_TYPE_WARP = 5;

            IntPtr devicePtr = IntPtr.Zero;
            IntPtr contextPtr = IntPtr.Zero;
            IntPtr dxgiDevicePtr = IntPtr.Zero;
            IntPtr d3dDevicePtr = IntPtr.Zero;
            try
            {
                // Passing a null feature level array uses the default levels (11.1 down to 9.1).
                int featureLevel = 0;
                int hr = D3D11CreateDevice(
                    IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    IntPtr.Zero, 0, D3D11_SDK_VERSION, out devicePtr, out featureLevel, out contextPtr);
                CaptureLog.Write("D3D11CreateDevice(HARDWARE) -> HRESULT=0x" + hr.ToString("X8") +
                                 (hr >= 0 ? ", featureLevel=0x" + featureLevel.ToString("X") : ""));
                if (hr < 0)
                {
                    // Software fallback (for example inside a VM without GPU acceleration).
                    hr = D3D11CreateDevice(
                        IntPtr.Zero, D3D_DRIVER_TYPE_WARP, IntPtr.Zero, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                        IntPtr.Zero, 0, D3D11_SDK_VERSION, out devicePtr, out featureLevel, out contextPtr);
                    CaptureLog.Write("D3D11CreateDevice(WARP) -> HRESULT=0x" + hr.ToString("X8") +
                                     (hr >= 0 ? ", featureLevel=0x" + featureLevel.ToString("X") : ""));
                    if (hr < 0)
                    {
                        throw new COMException("D3D11CreateDevice 失败", hr);
                    }
                }

                Guid iidDxgiDevice = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
                hr = Marshal.QueryInterface(devicePtr, ref iidDxgiDevice, out dxgiDevicePtr);
                CaptureLog.Write("QueryInterface(IDXGIDevice) -> HRESULT=0x" + hr.ToString("X8"));
                if (hr < 0)
                {
                    throw new COMException("获取 IDXGIDevice 失败", hr);
                }

                hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevicePtr, out d3dDevicePtr);
                CaptureLog.Write("CreateDirect3D11DeviceFromDXGIDevice -> HRESULT=0x" + hr.ToString("X8"));
                if (hr < 0)
                {
                    throw new COMException("创建 Direct3D 设备失败", hr);
                }

                return (IDirect3DDevice)Marshal.GetObjectForIUnknown(d3dDevicePtr);
            }
            finally
            {
                if (d3dDevicePtr != IntPtr.Zero) Marshal.Release(d3dDevicePtr);
                if (dxgiDevicePtr != IntPtr.Zero) Marshal.Release(dxgiDevicePtr);
                if (contextPtr != IntPtr.Zero) Marshal.Release(contextPtr);
                if (devicePtr != IntPtr.Zero) Marshal.Release(devicePtr);
            }
        }

        private static async Task<byte[]> EncodePngAsync(SoftwareBitmap bitmap)
        {
            int width = bitmap.PixelWidth;
            int height = bitmap.PixelHeight;

            byte[] pixels = new byte[width * height * 4];
            bitmap.CopyToBuffer(pixels.AsBuffer());

            using (var stream = new InMemoryRandomAccessStream())
            {
                BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Ignore,
                    (uint)width,
                    (uint)height,
                    96,
                    96,
                    pixels);
                await encoder.FlushAsync();

                stream.Seek(0);
                byte[] png = new byte[(int)stream.Size];
                using (var reader = new DataReader(stream.GetInputStreamAt(0)))
                {
                    await reader.LoadAsync((uint)stream.Size);
                    reader.ReadBytes(png);
                }
                CaptureLog.Write("PNG encoded: " + png.Length + " bytes (" + width + "x" + height + ")");
                return png;
            }
        }
    }
}
