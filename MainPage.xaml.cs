using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Imaging;

namespace aos_clipboard
{
    public sealed partial class MainPage : Page
    {
        private byte[] _imageData;

        // Keeps the screenshot stream alive while it is on the clipboard.
        private InMemoryRandomAccessStream _clipboardStream;

        private bool _isCapturing;

        // Matches the order of the items in CaptureDelayComboBox.
        private static readonly int[] CaptureDelayOptions = new int[] { 0, 5, 10, 15 };

        public MainPage()
        {
            this.InitializeComponent();
        }

        private async void PasteButton_Click(object sender, RoutedEventArgs e)
        {
            PasteButton.IsEnabled = false;
            try
            {
                DataPackageView clipboard = Clipboard.GetContent();
                if (clipboard == null || !clipboard.Contains(StandardDataFormats.Bitmap))
                {
                    return;
                }

                RandomAccessStreamReference bitmapReference = await clipboard.GetBitmapAsync();
                if (bitmapReference == null)
                {
                    return;
                }

                byte[] data;
                using (IRandomAccessStreamWithContentType clipboardStream = await bitmapReference.OpenReadAsync())
                {
                    if (clipboardStream.Size == 0)
                    {
                        return;
                    }

                    using (Stream input = clipboardStream.AsStreamForRead())
                    using (var memory = new MemoryStream())
                    {
                        await input.CopyToAsync(memory);
                        data = memory.ToArray();
                    }
                }

                if (data.Length == 0)
                {
                    return;
                }

                // Decode first. If the clipboard data is not a usable image,
                // the current preview is left unchanged.
                var bitmap = new BitmapImage();
                using (var imageStream = new MemoryStream(data, false))
                {
                    await bitmap.SetSourceAsync(imageStream.AsRandomAccessStream());
                }

                _imageData = data;
                PreviewImage.Source = bitmap;
                SaveButton.IsEnabled = true;
            }
            catch (Exception)
            {
                // Clipboard may be locked or may contain data that cannot be
                // decoded as an image. In that case do not paste anything.
            }
            finally
            {
                PasteButton.IsEnabled = true;
            }
        }

        private async void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            if (_imageData == null || _imageData.Length == 0)
            {
                return;
            }

            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                SuggestedFileName = "clipboard_image"
            };
            picker.FileTypeChoices.Add("PNG 图片", new List<string> { ".png" });
            picker.FileTypeChoices.Add("JPEG 图片", new List<string> { ".jpg" });

            StorageFile file = await picker.PickSaveFileAsync();
            if (file == null)
            {
                return;
            }

            SaveButton.IsEnabled = false;
            try
            {
                bool saveAsPng = string.Equals(file.FileType, ".png", StringComparison.OrdinalIgnoreCase);
                Guid encoderId = saveAsPng ? BitmapEncoder.PngEncoderId : BitmapEncoder.JpegEncoderId;
                BitmapAlphaMode alphaMode = saveAsPng ? BitmapAlphaMode.Straight : BitmapAlphaMode.Ignore;

                using (var sourceStream = new MemoryStream(_imageData, false))
                {
                    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(sourceStream.AsRandomAccessStream());
                    PixelDataProvider pixelData = await decoder.GetPixelDataAsync(
                        BitmapPixelFormat.Bgra8,
                        alphaMode,
                        new BitmapTransform(),
                        ExifOrientationMode.IgnoreExifOrientation,
                        ColorManagementMode.DoNotColorManage);

                    using (IRandomAccessStream outputStream = await file.OpenAsync(FileAccessMode.ReadWrite))
                    {
                        outputStream.Size = 0;

                        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(encoderId, outputStream);
                        encoder.SetPixelData(
                            BitmapPixelFormat.Bgra8,
                            alphaMode,
                            decoder.PixelWidth,
                            decoder.PixelHeight,
                            decoder.DpiX,
                            decoder.DpiY,
                            pixelData.DetachPixelData());

                        await encoder.FlushAsync();
                    }
                }
            }
            catch (Exception ex)
            {
                var dialog = new ContentDialog
                {
                    Title = "保存失败",
                    Content = ex.Message,
                    CloseButtonText = "确定"
                };
                await dialog.ShowAsync();
            }
            finally
            {
                SaveButton.IsEnabled = true;
            }
        }

        private async void CaptureButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isCapturing)
            {
                return;
            }

            _isCapturing = true;
            CaptureButton.IsEnabled = false;
            CaptureDelayComboBox.IsEnabled = false;
            int delaySeconds = GetSelectedCaptureDelaySeconds();
            CaptureLog.Write("CaptureButton_Click: begin, delay=" + delaySeconds + "s");
            try
            {
                // Ask the system ScreenCapture.exe (DXGI Desktop Duplication) to
                // capture the primary display, driven through the local telnet
                // server exactly like Andromeda Settings does. The selected
                // delay is waited out by cmd.exe on the device before
                // ScreenCapture.exe starts, so it does not depend on this app
                // staying in the foreground.
                byte[] capturedData = await TelnetScreenCapture.CaptureAsync(delaySeconds);
                if (capturedData == null || capturedData.Length == 0)
                {
                    CaptureLog.Write("CaptureButton_Click: capture returned no data");
                    throw new InvalidOperationException("ScreenCapture.exe 没有返回截图数据");
                }

                await ApplyCapturedImageAsync(capturedData);
                CaptureLog.Write("CaptureButton_Click: done, preview updated");
            }
            catch (Exception ex)
            {
                CaptureLog.Write("CaptureButton_Click: failed: " + ex.GetType().FullName + " HRESULT=0x" +
                                 ex.HResult.ToString("X8") + ": " + ex.Message);
                CaptureLog.Write("CaptureButton_Click: stack: " + ex.StackTrace);
                if (ex.InnerException != null)
                {
                    CaptureLog.Write("CaptureButton_Click: inner: " + ex.InnerException);
                }
                await CaptureLog.FlushAsync();

                string detail = ex.Message;
                if (!string.IsNullOrEmpty(CaptureLog.LastError))
                {
                    detail += "\r\n（日志写入失败：" + CaptureLog.LastError + "）";
                }
                if (!string.IsNullOrEmpty(CaptureLog.LocalLogPath))
                {
                    detail += "\r\n日志：" + CaptureLog.LocalLogPath;
                }

                var dialog = new ContentDialog
                {
                    Title = "截图失败",
                    Content = detail,
                    CloseButtonText = "确定"
                };
                await dialog.ShowAsync();
            }
            finally
            {
                _isCapturing = false;
                CaptureDelayComboBox.IsEnabled = true;
                CaptureButton.IsEnabled = true;
            }
        }

        private int GetSelectedCaptureDelaySeconds()
        {
            int index = CaptureDelayComboBox.SelectedIndex;
            if (index < 0 || index >= CaptureDelayOptions.Length)
            {
                return 0;
            }
            return CaptureDelayOptions[index];
        }

        private void ExitButton_Click(object sender, RoutedEventArgs e)
        {
            Application.Current.Exit();
        }

        private async Task ApplyCapturedImageAsync(byte[] capturedData)
        {
                // ScreenCapture.exe on this build writes JPEG. Decode whatever it
                // produced and normalize to PNG so the preview and the clipboard
                // get a well-known format (Save re-encodes to PNG or JPEG itself).
                byte[] pngData;
                using (var sourceStream = new MemoryStream(capturedData, false))
                {
                    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(sourceStream.AsRandomAccessStream());
                    PixelDataProvider pixelData = await decoder.GetPixelDataAsync(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Straight,
                        new BitmapTransform(),
                        ExifOrientationMode.IgnoreExifOrientation,
                        ColorManagementMode.DoNotColorManage);

                    using (var pngStream = new InMemoryRandomAccessStream())
                    {
                        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, pngStream);
                        encoder.SetPixelData(
                            BitmapPixelFormat.Bgra8,
                            BitmapAlphaMode.Straight,
                            decoder.PixelWidth,
                            decoder.PixelHeight,
                            decoder.DpiX,
                            decoder.DpiY,
                            pixelData.DetachPixelData());
                        await encoder.FlushAsync();
                        pngStream.Seek(0);

                        using (Stream pngRead = pngStream.AsStreamForRead())
                        using (var memory = new MemoryStream())
                        {
                            await pngRead.CopyToAsync(memory);
                            pngData = memory.ToArray();
                        }
                    }
                }

                // Put the screenshot on the clipboard as a bitmap.
                var clipboardStream = new InMemoryRandomAccessStream();
                await clipboardStream.WriteAsync(pngData.AsBuffer());
                clipboardStream.Seek(0);

                var dataPackage = new DataPackage();
                dataPackage.SetBitmap(RandomAccessStreamReference.CreateFromStream(clipboardStream));
                Clipboard.SetContent(dataPackage);
                try
                {
                    Clipboard.Flush();
                    CaptureLog.Write("CaptureButton_Click: Clipboard.SetContent + Flush done");
                }
                catch (Exception flushEx)
                {
                    // Flush is not available on older Windows builds; the
                    // content still stays on the clipboard while the app runs.
                    CaptureLog.Write("CaptureButton_Click: Clipboard.Flush failed (ignored): " + flushEx.Message);
                }

                InMemoryRandomAccessStream previousStream = _clipboardStream;
                _clipboardStream = clipboardStream;
                if (previousStream != null)
                {
                    previousStream.Dispose();
                }

                // Show the screenshot in the preview area as well.
                var bitmap = new BitmapImage();
                using (var imageStream = new MemoryStream(pngData, false))
                {
                    await bitmap.SetSourceAsync(imageStream.AsRandomAccessStream());
                }

                _imageData = pngData;
                PreviewImage.Source = bitmap;
                SaveButton.IsEnabled = true;
        }
    }
}
