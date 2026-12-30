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
        const string marker = "[이전 화면 출력 생략: 실행 로그 파일이 있는 경우 확인하세요.]";
        string notice = marker + Environment.NewLine;
        bool truncated = text.Length > TrimToCharacters - notice.Length;
        if (truncated) text = text[^(TrimToCharacters - notice.Length)..];
        if (truncated || target.TextLength + text.Length > MaxCharacters)
        {
            int remove = truncated ? target.TextLength :
                Math.Min(target.TextLength, Math.Max(0, target.TextLength + text.Length + notice.Length - TrimToCharacters));
            if (remove > 0)
            {
                target.Select(0, remove);
                target.SelectedText = string.Empty;
            }
            target.AppendText(notice);
        }
        target.AppendText(text);
    }
}
