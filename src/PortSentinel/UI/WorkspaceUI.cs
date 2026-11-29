using System.Globalization;
using System.Text;

namespace PortSentinel.UI;

// Общие компоненты новой оболочки: безопасный текст, выбор, постраничный список, кадр.
internal static class WorkspaceText
{
    public static string Safe(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var result = new StringBuilder();
        foreach (var rune in input.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            result.Append(category is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? " " : rune.ToString());
        }
        return result.ToString();
    }

    private static int Cells(Rune rune)
    {
        var category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark) return 0;
        int code = rune.Value;
        return code >= 0x1100 && (code <= 0x115f || code is >= 0x2e80 and <= 0xa4cf ||
            code is >= 0xac00 and <= 0xd7a3 || code is >= 0xf900 and <= 0xfaff ||
            code is >= 0xfe10 and <= 0xfe6f || code is >= 0xff00 and <= 0xff60 ||
            code is >= 0x1f000 and <= 0x1faff || code >= 0x20000) ? 2 : 1;
    }

    public static string Fit(string? input, int width, bool pad = false)
    {
        if (width <= 0) return "";
        var runes = Safe(input).EnumerateRunes().ToArray();
        bool trim = runes.Sum(Cells) > width;
        int limit = width - (trim ? 1 : 0), used = 0;
        var result = new StringBuilder();
        foreach (var rune in runes)
        {
            int next = Cells(rune);
            if (used + next > limit) break;
            result.Append(rune.ToString()); used += next;
        }
        if (trim) { result.Append('…'); used++; }
        if (pad) result.Append(' ', Math.Max(0, width - used));
        return result.ToString();
    }
}

internal sealed class WorkspaceSelection<T>(Func<T, string> key)
{
    public IReadOnlyList<T> Items { get; private set; } = [];
    public int Index { get; private set; }
    public T? Current => Items.Count == 0 ? default : Items[Index];

    public void Replace(IReadOnlyList<T> items, bool preserve = true)
    {
        string? previous = Items.Count > 0 && preserve ? key(Items[Index]) : null;
        Items = items;
        int found = previous is null ? -1 : Enumerable.Range(0, items.Count)
            .FirstOrDefault(i => key(items[i]) == previous, -1);
        Index = found >= 0 ? found : Math.Clamp(preserve ? Index : 0, 0, Math.Max(0, Items.Count - 1));
    }

    public void Move(int delta) => Index = (int)Math.Clamp((long)Index + delta, 0, Math.Max(0, Items.Count - 1));
    public int Start(int pageSize) => Index / Math.Max(1, pageSize) * Math.Max(1, pageSize);
    public int Pages(int pageSize) => Math.Max(1, (Items.Count + Math.Max(1, pageSize) - 1) / Math.Max(1, pageSize));
}

internal sealed record WorkspaceFrame(int Width, int Height, IReadOnlyList<string> Lines)
{
    public static WorkspaceFrame Create(int width, int height, IEnumerable<string> lines)
    {
        // Одна строка/колонка в запасе, чтобы последний символ не прокручивал консоль.
        width = Math.Max(0, width - 1); height = Math.Max(0, height - 1);
        return new(width, height, lines.Take(height).Select(s => WorkspaceText.Fit(s, width))
            .Concat(Enumerable.Repeat("", height)).Take(height).ToArray());
    }

    public IReadOnlyList<int> ChangedRows(WorkspaceFrame? previous) =>
        Enumerable.Range(0, Lines.Count).Where(i => previous is null ||
            previous.Width != Width || previous.Height != Height || previous.Lines[i] != Lines[i]).ToArray();
}

internal sealed class WorkspaceDisplay(Terminal terminal)
{
    private WorkspaceFrame? _previous;
    public void Invalidate() => _previous = null;

    public void Draw(WorkspaceFrame frame)
    {
        if (Console.IsOutputRedirected) return;
        try
        {
            if (_previous is null || _previous.Width != frame.Width || _previous.Height != frame.Height)
                terminal.Clear();
            Console.CursorVisible = false;
            Console.BackgroundColor = ConsoleColor.Black;
            Console.ForegroundColor = ConsoleColor.White;
            int top = Console.WindowTop, left = Console.WindowLeft;
            foreach (int row in frame.ChangedRows(_previous))
            {
                Console.SetCursorPosition(left, top + row);
                Console.Write(WorkspaceText.Fit(frame.Lines[row], frame.Width, pad: true));
            }
            _previous = frame;
        }
        catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException or InvalidOperationException)
        {
            // Изменение размеров окна между расчётом и записью: следующий кадр полный.
            _previous = null;
        }
    }

    public async Task<ConsoleKeyInfo?> ReadAsync(CancellationToken token)
    {
        int width = _previous?.Width + 1 ?? terminal.ViewportWidth, height = _previous?.Height + 1 ?? terminal.ViewportHeight;
        while (!token.IsCancellationRequested)
        {
            if (Console.KeyAvailable) return Console.ReadKey(intercept: true);
            if (terminal.ViewportWidth != width || terminal.ViewportHeight != height) return null;
            await Task.Delay(80, token);
        }
        token.ThrowIfCancellationRequested();
        return null;
    }
}

internal static class WorkspaceDialog
{
    public static string? Edit(string current, ConsoleKeyInfo key, int max = 100)
    {
        if (key.Key == ConsoleKey.Backspace) return current.Length == 0 ? current : current[..^1];
        if (key.Key == ConsoleKey.Delete) return "";
        if (!char.IsControl(key.KeyChar) && current.Length < max &&
            (key.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) == 0) return current + key.KeyChar;
        return null;
    }
}
