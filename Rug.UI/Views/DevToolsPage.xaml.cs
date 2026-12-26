using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;

using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;

using Rug.UI.Core.Models;
using Rug.UI.Helpers;
using Rug.UI.Models;
using Rug.UI.ViewModels;

using WinRT.Interop;

namespace Rug.UI.Views;

/// <summary>
/// Dev Tools sandbox page. Renders the WGC live preview into a WriteableBitmap with an
/// OCR box overlay, supports freezing the currently displayed frame for physical-pixel ROI
/// selection and on-demand PNG export, drives the Spy++-style crosshair window picker, and
/// mirrors the view-model's log/frame events onto the UI thread. All native work stays on
/// the view-model's background threads; this code-behind only touches UI objects.
/// </summary>
public sealed partial class DevToolsPage : Page
{
    private readonly DispatcherQueue _dispatcher;
    private readonly ObservableCollection<LogEntry> _logs = new();
    private WriteableBitmap? _bitmap;
    private bool _picking;
    private bool _coordPicking;
    private bool _draggingRoi;
    private uint _roiPointerId;
    private Point _roiDragStart;
    private bool _welcomed;
    private volatile bool _attached;

    public DevToolsViewModel ViewModel
    {
        get;
    }

    /// <summary>Log lines bound to the console ItemsControl (UI-thread only).</summary>
    public ObservableCollection<LogEntry> Logs => _logs;

    public DevToolsPage()
    {
        ViewModel = App.GetService<DevToolsViewModel>();
        InitializeComponent();
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _attached = true;
        ViewModel.Logged -= OnLogged;       // idempotent subscribe
        ViewModel.FrameReady -= OnFrameReady;
        ViewModel.FreezeStateCleared -= OnFreezeStateCleared;
        ViewModel.SelectedRoiChanged -= OnSelectedRoiChanged;
        ViewModel.MatchResultsChanged -= OnMatchResultsChanged;

        ViewModel.Logged += OnLogged;
        ViewModel.FrameReady += OnFrameReady;
        ViewModel.FreezeStateCleared += OnFreezeStateCleared;
        ViewModel.SelectedRoiChanged += OnSelectedRoiChanged;
        ViewModel.MatchResultsChanged += OnMatchResultsChanged;

        UpdateRoiOverlay(ViewModel.SelectedRoi);
        DrawMatchOverlay(ViewModel.CurrentMatchHits);

        if (!_welcomed)
        {
            _welcomed = true;
            ViewModel.OnViewReady();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _attached = false;
        CancelRoiDrag();
        ViewModel.Logged -= OnLogged;
        ViewModel.FrameReady -= OnFrameReady;
        ViewModel.FreezeStateCleared -= OnFreezeStateCleared;
        ViewModel.SelectedRoiChanged -= OnSelectedRoiChanged;
        ViewModel.MatchResultsChanged -= OnMatchResultsChanged;

        ClearPreviewVisuals();
        _ = ViewModel.OnPageUnloadedAsync();
    }

    // --- Crosshair window picker ----------------------------------------------

    private void Crosshair_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _picking = true;
        CrosshairButton.CapturePointer(e.Pointer);
        HoverText.Text = "拖动中……移到目标窗口后松开即绑定";
        e.Handled = true;
    }

    private void Crosshair_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_picking)
        {
            return;
        }

        WindowInfo? info = ViewModel.SpyCurrentWindow();
        HoverText.Text = info is null
            ? "悬停: 未检测到窗口"
            : $"悬停: {info.HexHwnd} \"{Truncate(info.Title, 28)}\" ({info.ProcessName}) {info.DpiPercent}%";
        e.Handled = true;
    }

    private void Crosshair_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_picking)
        {
            return;
        }

        _picking = false;
        CrosshairButton.ReleasePointerCapture(e.Pointer);
        HoverText.Text = "已绑定，见上方窗口信息卡片";
        _ = ViewModel.BindCurrentWindowCommand.ExecuteAsync(null);
        e.Handled = true;
    }

    private void Crosshair_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        // While dragging we hold pointer capture, so an exit is spurious — ignore it.
        if (_picking)
        {
            return;
        }
        HoverText.Text = "拖动准星到窗口以实时预览目标";
    }

    // --- Coordinate picker (client-space point for scripting) -----------------

    private void CoordPicker_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _coordPicking = true;
        CoordPicker.CapturePointer(e.Pointer);
        CoordHoverText.Text = "实时: " + ViewModel.SpyClientPointText();
        e.Handled = true;
    }

    private void CoordPicker_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_coordPicking)
        {
            return;
        }
        CoordHoverText.Text = "实时: " + ViewModel.SpyClientPointText();
        e.Handled = true;
    }

    private void CoordPicker_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_coordPicking)
        {
            return;
        }
        _coordPicking = false;
        CoordPicker.ReleasePointerCapture(e.Pointer);
        ViewModel.PickClientPoint();
        CoordHoverText.Text = "实时: —";
        e.Handled = true;
    }

    private void CopyCoord_Click(object sender, RoutedEventArgs e)
    {
        string raw = ViewModel.PickedPointRaw;
        if (string.IsNullOrEmpty(raw))
        {
            return;
        }
        var package = new DataPackage();
        package.SetText(raw);
        Clipboard.SetContent(package);
    }

    // --- Frozen-frame ROI selection & export ----------------------------------

    private void PreviewViewport_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_attached || !ViewModel.IsFrozen || ViewModel.FrozenSnapshot is not { } snap)
        {
            return;
        }

        PointerPoint point = e.GetCurrentPoint(PreviewViewport);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _draggingRoi = true;
        _roiPointerId = e.Pointer.PointerId;
        _roiDragStart = point.Position;
        PreviewViewport.CapturePointer(e.Pointer);
        ApplyRoiDrag(point.Position, snap);
        e.Handled = true;
    }

    private void PreviewViewport_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingRoi || e.Pointer.PointerId != _roiPointerId)
        {
            return;
        }

        if (!_attached || !ViewModel.IsFrozen || ViewModel.FrozenSnapshot is not { } snap)
        {
            CancelRoiDrag();
            return;
        }

        PointerPoint point = e.GetCurrentPoint(PreviewViewport);
        ApplyRoiDrag(point.Position, snap);
        e.Handled = true;
    }

    private void PreviewViewport_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingRoi || e.Pointer.PointerId != _roiPointerId)
        {
            return;
        }

        _draggingRoi = false;
        PreviewViewport.ReleasePointerCapture(e.Pointer);
        if (_attached && ViewModel.IsFrozen && ViewModel.FrozenSnapshot is { } snap)
        {
            PointerPoint point = e.GetCurrentPoint(PreviewViewport);
            ApplyRoiDrag(point.Position, snap);
        }
        e.Handled = true;
    }

    private void PreviewViewport_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_draggingRoi && e.Pointer.PointerId == _roiPointerId)
        {
            CancelRoiDrag();
            e.Handled = true;
        }
    }

    private void PreviewViewport_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_draggingRoi && e.Pointer.PointerId == _roiPointerId)
        {
            _draggingRoi = false;
        }
    }

    private void ApplyRoiDrag(Point current, FrozenFrameSnapshot snap)
    {
        Rug.UI.Core.Models.Rect? roi = DevToolsFreezeRoi.MapDragToFrameRect(
            _roiDragStart.X,
            _roiDragStart.Y,
            current.X,
            current.Y,
            PreviewViewport.ActualWidth,
            PreviewViewport.ActualHeight,
            snap.Frame.Width,
            snap.Frame.Height);
        ViewModel.SetSelectedRoi(roi);
        UpdateRoiOverlay(ViewModel.SelectedRoi);
    }

    private void CancelRoiDrag()
    {
        _draggingRoi = false;
        PreviewViewport.ReleasePointerCaptures();
    }

    private void CopyRoi_Click(object sender, RoutedEventArgs e)
    {
        string cliArg = ViewModel.RoiCliArgument;
        if (string.IsNullOrEmpty(cliArg))
        {
            return;
        }

        var package = new DataPackage();
        package.SetText(cliArg);
        Clipboard.SetContent(package);
        ViewModel.ExportStatusText = $"已复制 CLI 参数：{cliArg}";
    }

    private async void SaveFullFrame_Click(object sender, RoutedEventArgs e)
    {
        if (!_attached || ViewModel.IsClosing)
        {
            return;
        }
        await ViewModel.ExportFullFrameAsync(PickPngSavePathAsync);
    }

    private async void ExportRoi_Click(object sender, RoutedEventArgs e)
    {
        if (!_attached || ViewModel.IsClosing)
        {
            return;
        }
        await ViewModel.ExportSelectedRoiAsync(PickPngSavePathAsync);
    }

    private async void BrowseTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (!_attached || ViewModel.IsClosing || !ViewModel.IsFrozen)
        {
            return;
        }

        try
        {
            await ViewModel.BrowseTemplateAsync(PickTemplatePathAsync);
        }
        catch (Exception ex)
        {
            if (_attached && !ViewModel.IsClosing)
            {
                ViewModel.ReportTemplatePickerFailure(ex);
            }
        }
    }

    private async Task<string?> PickTemplatePathAsync()
    {
        if (!_attached || ViewModel.IsClosing || !ViewModel.IsFrozen)
        {
            return null;
        }

        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            ViewMode = PickerViewMode.Thumbnail,
        };
        picker.FileTypeFilter.Add(".png");

        nint hwnd = WindowNative.GetWindowHandle(App.MainWindow);
        InitializeWithWindow.Initialize(picker, hwnd);

        StorageFile? file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    private async Task<string?> PickPngSavePathAsync(string suggestedFileName)
    {
        if (!_attached || ViewModel.IsClosing)
        {
            return null;
        }

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            SuggestedFileName = suggestedFileName,
            DefaultFileExtension = ".png",
        };
        picker.FileTypeChoices.Add("PNG 图片", new List<string> { ".png" });

        nint hwnd = WindowNative.GetWindowHandle(App.MainWindow);
        InitializeWithWindow.Initialize(picker, hwnd);

        StorageFile? file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    private void OnFreezeStateCleared(object? sender, EventArgs e)
    {
        void Apply()
        {
            if (!_attached)
            {
                return;
            }
            CancelRoiDrag();
            UpdateRoiOverlay(null);
            DrawMatchOverlay(Array.Empty<TemplateMatchResult>());
            if (!ViewModel.IsPreviewRunning && !ViewModel.IsFrozen)
            {
                ClearPreviewVisuals();
            }
        }

        if (_dispatcher.HasThreadAccess)
        {
            Apply();
        }
        else
        {
            _dispatcher.TryEnqueue(Apply);
        }
    }

    private void OnSelectedRoiChanged(object? sender, Rug.UI.Core.Models.Rect? roi)
    {
        void Apply()
        {
            if (_attached)
            {
                UpdateRoiOverlay(roi);
            }
        }

        if (_dispatcher.HasThreadAccess)
        {
            Apply();
        }
        else
        {
            _dispatcher.TryEnqueue(Apply);
        }
    }

    private void UpdateRoiOverlay(Rug.UI.Core.Models.Rect? roi)
    {
        if (roi is not { } r || r.Width <= 0 || r.Height <= 0 || !ViewModel.IsFrozen)
        {
            RoiSelectionRect.Visibility = Visibility.Collapsed;
            return;
        }

        Canvas.SetLeft(RoiSelectionRect, r.X);
        Canvas.SetTop(RoiSelectionRect, r.Y);
        RoiSelectionRect.Width = r.Width;
        RoiSelectionRect.Height = r.Height;
        RoiSelectionRect.StrokeThickness = Math.Max(1.0, Math.Min(2.0, Math.Min(r.Width, r.Height)));
        RoiSelectionRect.Visibility = Visibility.Visible;
    }

    private void OnMatchResultsChanged(object? sender, IReadOnlyList<TemplateMatchResult> hits)
    {
        void Apply()
        {
            if (_attached)
            {
                DrawMatchOverlay(hits);
            }
        }

        if (_dispatcher.HasThreadAccess)
        {
            Apply();
        }
        else
        {
            _dispatcher.TryEnqueue(Apply);
        }
    }

    private void DrawMatchOverlay(IReadOnlyList<TemplateMatchResult> hits)
    {
        MatchOverlayCanvas.Children.Clear();
        if (!ViewModel.IsFrozen || hits.Count == 0)
        {
            return;
        }

        var stroke = new SolidColorBrush(Color.FromArgb(0xFF, 0x00, 0xE6, 0x76)); // Lime Green (distinct from Gold OCR & Cyan ROI)
        var fill = new SolidColorBrush(Color.FromArgb(0x28, 0x00, 0xE6, 0x76));
        var badgeBg = new SolidColorBrush(Color.FromArgb(0xCC, 0x10, 0x10, 0x10));

        for (int i = 0; i < hits.Count; i++)
        {
            TemplateMatchResult hit = hits[i];
            int w = Math.Max(1, hit.Width);
            int h = Math.Max(1, hit.Height);
            var rect = new Rectangle
            {
                Width = w,
                Height = h,
                Stroke = stroke,
                StrokeThickness = Math.Max(1.0, Math.Min(2.0, Math.Min(w, h))),
                Fill = fill,
            };
            Canvas.SetLeft(rect, hit.X);
            Canvas.SetTop(rect, hit.Y);
            MatchOverlayCanvas.Children.Add(rect);

            string badgeText = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"#{i + 1} ({hit.X},{hit.Y},{hit.Width}×{hit.Height}) {hit.Score:F4}");
            var label = new TextBlock
            {
                Text = badgeText,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                Foreground = stroke,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(label, $"DevToolsMatchOverlayLabel{i + 1}");
            var badge = new Border
            {
                Background = badgeBg,
                Padding = new Thickness(3, 1, 3, 1),
                CornerRadius = new CornerRadius(2),
                Child = label,
            };
            Canvas.SetLeft(badge, Math.Max(0, hit.X));
            Canvas.SetTop(badge, hit.Y >= 18 ? hit.Y - 18 : hit.Y + 2);
            MatchOverlayCanvas.Children.Add(badge);
        }
    }

    private void ClearPreviewVisuals()
    {
        RoiSelectionRect.Visibility = Visibility.Collapsed;
        MatchOverlayCanvas.Children.Clear();
        OverlayCanvas.Children.Clear();
        _bitmap = null;
        PreviewImage.Source = null;
    }

    // --- Preview rendering ----------------------------------------------------

    private void OnFrameReady(object? sender, PreviewFrame pf)
    {
        if (!_attached || ViewModel.IsClosing || ViewModel.IsFrozen ||
            pf.SessionGeneration != ViewModel.PreviewSessionGeneration ||
            (pf.TargetHwnd != 0 && ViewModel.BoundWindow?.Hwnd != pf.TargetHwnd))
        {
            return;
        }

        _dispatcher.TryEnqueue(() =>
        {
            if (!_attached || ViewModel.IsClosing || ViewModel.IsFrozen ||
                pf.SessionGeneration != ViewModel.PreviewSessionGeneration ||
                (pf.TargetHwnd != 0 && ViewModel.BoundWindow?.Hwnd != pf.TargetHwnd))
            {
                return;
            }
            RenderFrame(pf);
        });
    }

    private void RenderFrame(PreviewFrame pf)
    {
        CapturedFrame frame = pf.Frame;
        int w = frame.Width, h = frame.Height;
        if (w <= 0 || h <= 0 || frame.Pixels.Length == 0)
        {
            return;
        }

        if (_bitmap is null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
        {
            _bitmap = new WriteableBitmap(w, h);
            PreviewImage.Source = _bitmap;
            PreviewRoot.Width = w;    // frame-space; the Viewbox scales it to fit
            PreviewRoot.Height = h;
        }

        int rowBytes = w * 4;
        try
        {
            using var stream = _bitmap.PixelBuffer.AsStream();
            for (int y = 0; y < h; y++)
            {
                int src = y * frame.Stride;
                if (src + rowBytes > frame.Pixels.Length)
                {
                    break;
                }
                stream.Write(frame.Pixels, src, rowBytes);
            }
        }
        catch (Exception)
        {
            return;  // a frame arriving mid-resize; skip it
        }
        _bitmap.Invalidate();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PreviewImage, $"Captured preview {w}x{h}");

        DrawOverlay(pf.Boxes);
        ViewModel.RecordDisplayedFrame(pf);
    }

    private void DrawOverlay(IReadOnlyList<OcrTextBlock> boxes)
    {
        OverlayCanvas.Children.Clear();
        if (boxes.Count == 0)
        {
            return;
        }

        var stroke = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xD7, 0x00));
        var fill = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xD7, 0x00));

        foreach (OcrTextBlock box in boxes)
        {
            Rug.UI.Core.Models.Rect r = box.BoundingBox;
            var rect = new Rectangle
            {
                Width = Math.Max(1, r.Width),
                Height = Math.Max(1, r.Height),
                Stroke = stroke,
                StrokeThickness = 2,
                Fill = fill,
            };
            Canvas.SetLeft(rect, r.X);
            Canvas.SetTop(rect, r.Y);
            OverlayCanvas.Children.Add(rect);

            if (!string.IsNullOrEmpty(box.Text))
            {
                double fs = Math.Max(10, r.Height * 0.85);
                var label = new TextBlock
                {
                    Text = box.Text,
                    FontSize = fs,
                    Foreground = stroke,
                };
                Canvas.SetLeft(label, r.X);
                Canvas.SetTop(label, Math.Max(0, r.Y - fs));
                OverlayCanvas.Children.Add(label);
            }
        }
    }

    // --- Console log ----------------------------------------------------------

    private void OnLogged(object? sender, LogEntry entry)
    {
        if (!_attached || ViewModel.IsClosing) return;
        _dispatcher.TryEnqueue(() =>
        {
            if (!_attached || ViewModel.IsClosing) return;
            _logs.Add(entry);
            while (_logs.Count > 2000)
            {
                _logs.RemoveAt(0);
            }
            LogScroller.ChangeView(null, LogScroller.ScrollableHeight, null);
        });
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e) => _logs.Clear();

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        string text = string.Join(Environment.NewLine, _logs.Select(l => l.Line));
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    // --- x:Bind helpers -------------------------------------------------------

    private Visibility ToReverseVisibility(bool hasFrame)
        => hasFrame ? Visibility.Collapsed : Visibility.Visible;

    private Visibility ToNonEmptyVisibility(string? text)
        => string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;

    private static string Truncate(string s, int max)
        => string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";
}
