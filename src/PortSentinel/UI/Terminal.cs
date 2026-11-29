using System.Runtime.InteropServices;

namespace PortSentinel.UI;

internal sealed class Terminal
{
    private static readonly string[] SpinnerFrames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];

    public Terminal(bool animationsEnabled, bool monochrome = false)
    {
        AnimationsEnabled = animationsEnabled;
        Monochrome = monochrome;
        TryEnableVirtualTerminal();
    }

    public bool AnimationsEnabled { get; }
    public bool Monochrome { get; }
    public int ViewportWidth => Math.Max(1, SafeWindowWidth());
    public int ViewportHeight => Math.Max(1, SafeWindowHeight());

    private ConsoleColor Ink(ConsoleColor color) => Monochrome
        ? color == ConsoleColor.DarkGray ? ConsoleColor.Gray : ConsoleColor.White
        : color;

    private void SetColor(ConsoleColor color)
    {
        if (Console.IsOutputRedirected) return;
        Console.ForegroundColor = Ink(color);
        if (Monochrome) Console.BackgroundColor = ConsoleColor.Black;
    }

    private void ResetInk()
    {
        if (Console.IsOutputRedirected) return;
        Console.ResetColor();
        if (Monochrome)
        {
            Console.BackgroundColor = ConsoleColor.Black;
            Console.ForegroundColor = ConsoleColor.White;
        }
    }

    public int Width => Math.Max(80, SafeWindowWidth());

    public int Height => Math.Max(25, SafeWindowHeight());

    public void Clear()
    {
        ResetInk();
        if (!Console.IsOutputRedirected) Console.Clear();
    }

    public void Write(string text, ConsoleColor color = ConsoleColor.Gray)
    {
        SetColor(color);
        Console.Write(text);
        ResetInk();
    }

    public void WriteLine(string text = "", ConsoleColor color = ConsoleColor.Gray)
    {
        SetColor(color);
        Console.WriteLine(text);
        ResetInk();
    }

    public void Rule(string? title = null)
    {
        int width = Math.Min(Width - 2, 112);
        if (string.IsNullOrWhiteSpace(title))
        {
            WriteLine(new string('─', width), ConsoleColor.DarkCyan);
            return;
        }

        string prefix = $"── {title} ";
        int tail = Math.Max(0, width - prefix.Length);
        WriteLine(prefix + new string('─', tail), ConsoleColor.DarkCyan);
    }

    public void Box(IEnumerable<string> lines, string? title = null, ConsoleColor color = ConsoleColor.DarkCyan)
    {
        string[] materialized = lines.ToArray();
        int contentWidth = materialized.Length == 0 ? 20 : materialized.Max(VisibleLength);
        if (!string.IsNullOrWhiteSpace(title))
        {
            contentWidth = Math.Max(contentWidth, VisibleLength(title) + 2);
        }

        contentWidth = Math.Min(contentWidth, Width - 6);
        WriteLine("┌" + new string('─', contentWidth + 2) + "┐", color);
        if (!string.IsNullOrWhiteSpace(title))
        {
            Write("│ ", color);
            Write(PadOrTrim(title, contentWidth), ConsoleColor.Cyan);
            WriteLine(" │", color);
            WriteLine("├" + new string('─', contentWidth + 2) + "┤", color);
        }

        foreach (string line in materialized)
        {
            Write("│ ", color);
            Write(PadOrTrim(line, contentWidth));
            WriteLine(" │", color);
        }

        WriteLine("└" + new string('─', contentWidth + 2) + "┘", color);
    }

    public async Task<T> RunWithSpinnerAsync<T>(string label, Task<T> operation)
    {
        if (!AnimationsEnabled)
        {
            WriteLine($"[•] {label}...", ConsoleColor.Cyan);
            return await operation;
        }

        int left = Console.CursorLeft;
        int top = Console.CursorTop;
        int frame = 0;
        bool cursor = Console.CursorVisible;
        Console.CursorVisible = false;
        try
        {
            while (!operation.IsCompleted)
            {
                SetCursorSafe(left, top);
                Write($"{SpinnerFrames[frame++ % SpinnerFrames.Length]} ", ConsoleColor.Cyan);
                Write(PadOrTrim(label, Math.Max(1, ViewportWidth - 8)), ConsoleColor.Gray);
                await Task.Delay(70);
            }
            T result = await operation;
            SetCursorSafe(left, top);
            WriteLine("✔ " + PadOrTrim(label, Math.Max(1, ViewportWidth - 8)), ConsoleColor.Green);
            return result;
        }
        catch
        {
            SetCursorSafe(left, top);
            WriteLine("! " + PadOrTrim(label, Math.Max(1, ViewportWidth - 8)), ConsoleColor.Yellow);
            throw;
        }
        finally { Console.CursorVisible = cursor; }
    }

    public async Task RunIntroAsync()
    {
        if (!AnimationsEnabled)
        {
            return;
        }

        Clear();
        Console.CursorVisible = false;
        string[] stages =
        [
            "Инициализация сетевых модулей",
            "Подключение Windows IP Helper API",
            "Загрузка интерфейса Control Center"
        ];

        foreach (string stage in stages)
        {
            for (int index = 0; index <= 24; index++)
            {
                SetCursorSafe(0, 0);
                AsciiLogo.Draw(this, compact: true);
                WriteLine();
                WriteLine($"  {stage}", ConsoleColor.Cyan);
                Write("  [", ConsoleColor.DarkGray);
                int filled = index;
                Write(new string('█', filled), ConsoleColor.Cyan);
                Write(new string('░', 24 - filled), ConsoleColor.DarkGray);
                WriteLine($"] {index * 100 / 24,3}%", ConsoleColor.DarkGray);
                await Task.Delay(12);
            }
        }
    }

    public static string PadOrTrim(string text, int width)
    {
        if (width <= 0)
        {
            return string.Empty;
        }

        string value = text ?? string.Empty;
        if (value.Length > width)
        {
            return width <= 1 ? value[..width] : value[..(width - 1)] + "…";
        }

        return value.PadRight(width);
    }

    public static void ResetConsole()
    {
        try
        {
            Console.ResetColor();
            Console.CursorVisible = true;
        }
        catch
        {
            // Console may already be unavailable during process shutdown.
        }
    }

    private static int VisibleLength(string text) => text?.Length ?? 0;

    private static int SafeWindowWidth()
    {
        try
        {
            return Console.WindowWidth;
        }
        catch
        {
            return 100;
        }
    }

    private static int SafeWindowHeight()
    {
        try
        {
            return Console.WindowHeight;
        }
        catch
        {
            return 30;
        }
    }

    private static void SetCursorSafe(int left, int top)
    {
        try
        {
            Console.SetCursorPosition(Math.Max(0, left), Math.Max(0, top));
        }
        catch
        {
            // Redirected or resized terminals can reject cursor positioning.
        }
    }

    private static void TryEnableVirtualTerminal()
    {
        try
        {
            IntPtr handle = GetStdHandle(-11);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                return;
            }

            if (GetConsoleMode(handle, out uint mode))
            {
                SetConsoleMode(handle, mode | 0x0004);
            }
        }
        catch
        {
            // Colors still work through ConsoleColor without VT mode.
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr consoleHandle, out uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr consoleHandle, uint mode);
}
