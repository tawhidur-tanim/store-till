using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;

namespace StoreTill.WindowTests;

/// <summary>The running till, worked through UI Automation.</summary>
internal sealed class TillWindow : IDisposable
{
    private readonly UIA3Automation _automation = new();
    private readonly Process _process;
    private AutomationElement _window = null!;

    private TillWindow(Process process) => _process = process;

    public static TillWindow Start(string program, string folder, string api)
    {
        // Or the pictures would be cut off on a screen that is scaled up.
        SetProcessDPIAware();
        var start = new ProcessStartInfo(program);
        start.Environment["STORE_TILL_FOLDER"] = folder;
        start.Environment["STORE_TILL_API"] = api;
        return new TillWindow(Process.Start(start)!);
    }

    /// <summary>Waits for the till's window with this title, and works in it from then on.</summary>
    public void Open(string title)
    {
        // The last window may have closed, so a picture of a failed wait must not use it.
        _window = null!;
        _window = Find(() => _automation.GetDesktop().FindFirstChild(c => c.ByProcessId(_process.Id).And(c.ByName(title))), $"the window {title}");
    }

    public void Until(Func<bool> done, string what, int seconds = 20)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            Assert.False(_process.HasExited, $"The till closed while waiting for {what}.");
            if (clock.Elapsed > TimeSpan.FromSeconds(seconds))
            {
                Picture("failed");
                Assert.Fail($"Waited {seconds} seconds for {what}.");
            }
            Thread.Sleep(50);
        }
    }

    public void Shows(string text, int seconds = 20) =>
        Until(() => _window.FindFirstDescendant(c => c.ByName(text)) is not null, $"\"{text}\"", seconds);

    public void Type(string box, string text) => Box(box).Patterns.Value.Pattern.SetValue(text);

    public string Value(string box) => Box(box).Patterns.Value.Pattern.Value.Value;

    public void Press(string button) =>
        Find(() => _window.FindFirstDescendant(c => c.ByControlType(ControlType.Button).And(c.ByName(button))) is { IsEnabled: true } found ? found : null,
            $"the button {button}").Patterns.Invoke.Pattern.Invoke();

    public void Choose(string name) =>
        Find(() => _window.FindFirstDescendant(c => c.ByName(name).And(c.ByControlType(ControlType.TabItem).Or(c.ByControlType(ControlType.RadioButton)))), name)
            .Patterns.SelectionItem.Pattern.Select();

    // The heading over a list has the same name as the list.
    public void PickFirst(string list) =>
        Find(() => _window.FindFirstDescendant(c => c.ByName(list).And(c.ByClassName("ListView")))
                ?.FindFirstDescendant(c => c.ByControlType(ControlType.DataItem)), $"a row in {list}")
            .Patterns.SelectionItem.Pattern.Select();

    /// <summary>Saves the till's window, and nothing else on the screen, if STORE_TILL_PICTURES names a folder.</summary>
    public void Picture(string name)
    {
        if (Environment.GetEnvironmentVariable("STORE_TILL_PICTURES") is not { Length: > 0 } folder || _window is null)
            return;
        Directory.CreateDirectory(folder);
        var area = _window.BoundingRectangle;
        using var picture = new Bitmap(area.Width, area.Height);
        using (var graphics = Graphics.FromImage(picture))
        {
            var target = graphics.GetHdc();
            // Asks the window to draw itself, so anything in front of it is left out. 2 includes what WPF draws.
            PrintWindow(_window.Properties.NativeWindowHandle.Value, target, 2);
            graphics.ReleaseHdc(target);
        }
        // Leaves off the see-through edge Windows puts round a window, which would come out black.
        _ = DwmGetWindowAttribute(_window.Properties.NativeWindowHandle.Value, 9, out var seen, Marshal.SizeOf<Edges>());
        var shown = Rectangle.FromLTRB(seen.Left, seen.Top, seen.Right, seen.Bottom);
        shown.Offset(-area.X, -area.Y);
        using var trimmed = picture.Clone(Rectangle.Intersect(shown, new Rectangle(Point.Empty, picture.Size)), picture.PixelFormat);
        trimmed.Save(Path.Combine(folder, $"{name}.png"), ImageFormat.Png);
    }

    public void Close()
    {
        _window.Patterns.Window.Pattern.Close();
        Assert.True(_process.WaitForExit(TimeSpan.FromSeconds(20)), "The till did not close.");
        Assert.Equal(0, _process.ExitCode);
    }

    public void Dispose()
    {
        // Only still running if the test failed part way.
        if (!_process.HasExited)
        {
            _process.Kill();
            _process.WaitForExit();
        }
        _process.Dispose();
        _automation.Dispose();
    }

    private AutomationElement Box(string id) => Find(() => _window.FindFirstDescendant(c => c.ByAutomationId(id)), id);

    private AutomationElement Find(Func<AutomationElement?> find, string what)
    {
        AutomationElement? found = null;
        Until(() => (found = find()) is not null, what);
        return found!;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Edges
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, int attribute, out Edges value, int size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(nint window, nint target, uint flags);
}
