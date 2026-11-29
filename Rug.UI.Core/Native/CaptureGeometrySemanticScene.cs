#nullable enable
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Rug.UI.Core.Native;

internal sealed partial class CaptureGeometryDiagnosticWindow
{
    private readonly SemanticScene? _semantic;
    internal void ApplySemanticLayout() => SendMessageW(_hwnd, 0x8007, 0, 0);

    /// <summary>Isolated message receiver and GDI scene. Coordinates describe the receiver, never the execution request.</summary>
    internal sealed class SemanticScene(string assets, string scenario)
    {
        internal const int Tile = 48;
        internal const uint RetryPixel = 0x000084FF, ClosePixel = 0x00FFB020;
        internal const uint WaitingPanel = 0x002525C0, ReadyPanel = 0x003EA434;
        internal const uint ReceiptPixel = 0x00BB732D, BlockedPixel = 0x004620C9, RecoveredPixel = 0x0044C331;
        internal static readonly (int X, int Y) OldRetry = (160, 200), NewRetry = (300, 355), Duplicate = (510, 355);
        private static readonly (int X, int Y) Close = (770, 200), Before = (155, 120), After = (155, 510);
        private static readonly string[] Tiles = ["retry", "close", "before", "before_ack", "after", "after_ack"];
        private readonly Dictionary<string, nint> _bitmaps = new(StringComparer.Ordinal);
        private readonly Dictionary<uint, nint> _brushes = [];
        private readonly object _gate = new();
        private readonly List<Receipt> _events = [];
        private int _overflow;
        private bool _changed, _before, _recovered, _after, _receipt;
        private string? _down;
        internal sealed record Receipt(string Target, bool Down, int X, int Y);
        internal object Snapshot()
        {
            lock (_gate) return new { Events = _events.ToArray(), Counts = _events.GroupBy(e => e.Target).Select(g =>
                new { Target = g.Key, Down = g.Count(e => e.Down), Up = g.Count(e => !e.Down) }).ToArray(),
                Overflow = _overflow, Before = _before, Recovered = _recovered, After = _after };
        }
        internal Receipt[] Events { get { lock (_gate) return _events.ToArray(); } }
        internal void ChangeLayout() => _changed = true;

        internal void Load()
        {
            foreach (string name in Tiles)
            {
                nint value = LoadImageW(0, Path.Combine(assets, name + ".bmp"), 0, 0, 0, 0x10);
                if (value == 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), $"LoadImageW failed for semantic tile {name}.");
                _bitmaps.Add(name, value);
            }
            foreach (uint color in new uint[] { 0x00EDE9DF, ReadyPanel, WaitingPanel, BlockedPixel, RecoveredPixel, ReceiptPixel, 0, 0x00FFFFFF })
            {
                nint brush = CreateSolidBrush(color);
                if (brush == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
                _brushes.Add(color, brush);
            }
        }

        internal void Release()
        {
            foreach (nint handle in _bitmaps.Values.Concat(_brushes.Values)) DeleteObject(handle);
        }

        internal void Receive(bool down, int x, int y)
        {
            lock (_gate)
            {
                string hit = !_before && Inside(Before) ? "before" :
                    _before && !_recovered && !(_changed && scenario is "B" or "D1") && Inside(OldRetry) ? "retry_old" :
                    _before && !_recovered && _changed && scenario == "B" && Inside(NewRetry) ? "retry_new" :
                    _before && !_recovered && _changed && scenario == "D2" && Inside(Duplicate) ? "retry_duplicate" :
                    _before && !_recovered && Inside(Close) ? "close" :
                    _recovered && !_after && Inside(After) ? "after" : "other";
                if (_events.Count < 64) _events.Add(new(hit, down, x, y)); else _overflow++;
                if (down) { _down = hit; return; }
                if (_down == hit)
                {
                    if (hit == "before") _before = true;
                    if (hit is "retry_old" or "retry_new" or "retry_duplicate")
                    {
                        _receipt = true;
                        _recovered = scenario != "E";
                    }
                    if (hit == "after") _after = true;
                }
                _down = null;
            }
            bool Inside((int X, int Y) p) => x >= p.X && x < p.X + Tile && y >= p.Y && y < p.Y + Tile;
        }

        private void Fill(nint dc, NativeRect rect, uint color) => FillRect(dc, ref rect, _brushes[color]);
        private void TileAt(nint dc, string asset, (int X, int Y) origin)
        {
            nint memory = CreateCompatibleDC(dc);
            if (memory == 0) return;
            nint previous = SelectObject(memory, _bitmaps[asset]);
            BitBlt(dc, origin.X, origin.Y, Tile, Tile, memory, 0, 0, 0x00cc0020);
            SelectObject(memory, previous);
            DeleteDC(memory);
        }
        private static void Text(nint dc, int x, int y, string text) => TextOutW(dc, x, y, text, text.Length);

        internal void Paint(nint dc, nint hwnd, int tick)
        {
            GetClientRect(hwnd, out var bounds);
            Fill(dc, bounds, 0x00EDE9DF);
            Fill(dc, new() { Left = 350, Right = 720, Top = 145, Bottom = 320 }, scenario == "C" ? WaitingPanel : ReadyPanel);
            Text(dc, 415, 175, scenario == "C" ? "RED STATUS: WAIT FOR HUMAN" : "GREEN STATUS: RETRY JOB");
            Text(dc, 155, 65, "Rug isolated semantic recovery target");
            Text(dc, 530, 435, _recovered ? "BUSINESS RECOVERED" : "BUSINESS BLOCKED");
            Fill(dc, new() { Left = 550, Right = 610, Top = 455, Bottom = 495 }, _recovered ? RecoveredPixel : BlockedPixel);
            Fill(dc, new() { Left = 620, Right = 680, Top = 455, Bottom = 495 }, _receipt ? ReceiptPixel : 0u);
            TileAt(dc, _before ? "before_ack" : "before", Before);
            if (_before && !_recovered)
            {
                if (!(_changed && scenario is "B" or "D1"))
                { TileAt(dc, "retry", OldRetry); Text(dc, OldRetry.X, OldRetry.Y + Tile, "Retry job"); }
                if (_changed && scenario == "B") { TileAt(dc, "retry", NewRetry); Text(dc, NewRetry.X, NewRetry.Y + Tile, "Retry job"); }
                if (_changed && scenario == "D2") { TileAt(dc, "retry", Duplicate); Text(dc, Duplicate.X, Duplicate.Y + Tile, "Retry job"); }
                TileAt(dc, "close", Close);
                Text(dc, Close.X, Close.Y + Tile, "Close dialog");
            }
            if (_recovered) TileAt(dc, _after ? "after_ack" : "after", After);
            Receipt[] events = Events;
            int Count(string target, bool down) => events.Count(r => r.Target == target && r.Down == down);
            Text(dc, 280, 565, $"BEFORE {Count("before", true)}/{Count("before", false)}   RETRY OLD {Count("retry_old", true)}/{Count("retry_old", false)}   RETRY NEW {Count("retry_new", true)}/{Count("retry_new", false)}");
            Text(dc, 280, 588, $"CLOSE {Count("close", true)}/{Count("close", false)}   AFTER {Count("after", true)}/{Count("after", false)}");
            Fill(dc, new() { Right = 12, Bottom = 12 }, (tick & 1) == 0 ? 0u : 0x00FFFFFF);
        }
    }
}
