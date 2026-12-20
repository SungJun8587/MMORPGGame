using System;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Bounds live WinForms output without affecting the full execution log on disk.</summary>
internal static class BoundedExecutionOutput
{
    private const int MaxCharacters = 300_000;
    private const int TrimToCharacters = 200_000;

    internal static void Append(TextBox target, string line)
    {
        if (target.IsDisposed || target.Disposing) return;
        AppendBatch(target, line + Environment.NewLine);
    }

    internal static void AppendBatch(TextBox target, string text)
    {
        if (target.IsDisposed || target.Disposing) return;
        if (text.Length > MaxCharacters) text = text[^MaxCharacters..];
        if (target.TextLength + text.Length > MaxCharacters)
        {
            // Trim only when necessary to avoid quadratic copying on every line.
            var remove = Math.Max(0, target.TextLength + text.Length - TrimToCharacters);
            remove = Math.Min(remove, target.TextLength);
            target.Select(0, remove);
            target.SelectedText = string.Empty;
            if (remove > 0)
                target.AppendText("[이전 화면 출력 생략: 전체 로그는 실행 로그 파일에 보관됩니다.]" + Environment.NewLine);
        }
        target.AppendText(text);
    }
}
