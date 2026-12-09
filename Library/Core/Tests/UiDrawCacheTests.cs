using Core.Ui;
using Xunit;

namespace Core.Tests;

/// <summary>그리기에서 다시 쓰는 값(맞춘 제목, 줄바꿈한 도움말, 머리줄 글, 공유 글자 모양)이 원래 값을 따라가는지 확인한다.</summary>
public sealed class UiDrawCacheTests
{
    private sealed class TextCanvas : IUiCanvas
    {
        public readonly List<(string Text, UiTextStyle Style)> Texts = new();
        public void Fill(UiRect r, int argb, float radius = 0) { }
        public void Gradient(UiRect r, int topArgb, int bottomArgb, float radius = 0) { }
        public void Stroke(UiRect r, int argb, float width = 1, float radius = 0) { }
        public void Panel(UiRect r, int accentArgb) { }
        public void Line(float x1, float y1, float x2, float y2, int argb, float width = 1) { }
        public void Text(string s, UiRect r, UiTextStyle style) => Texts.Add((s, style));
        public void Measure(string s, UiTextStyle style, float maxWidth, out float width, out float height) { width = s.Length * style.Size * 0.5f; height = style.Size; }
        public void Icon(UiIconKind kind, uint id, UiRect r, int grade) { }
        public void PushClip(UiRect r) { }
        public void PopClip() { }
        public void PushScale(float scale, float cx, float cy) { }
        public void PopScale() { }
    }

    private static List<string> Draw(UiManager manager)
    {
        var canvas = new TextCanvas();
        manager.Draw(canvas);
        return canvas.Texts.Select(t => t.Text).ToList();
    }

    [Fact]
    public void CachedTextsFollowTheirSources()
    {
        var manager = new UiManager();
        manager.Resize(1280, 720);
        manager.Register("w", () => new UiWindow("w", "처음 제목", 300, 200));
        manager.Open("w");
        manager.Tracker.Title = "퀘스트";
        manager.Tracker.Count = 1;
        manager.Tracker.Lines.Add(new UiTrackerLine { Text = "줄" });
        manager.Update(1000);
        manager.Hint("첫 도움말");

        var texts = Draw(manager);
        Assert.Contains("처음 제목", texts);
        Assert.Contains("퀘스트 (1)", texts);
        Assert.Contains("첫 도움말", texts);

        manager.Windows[0].Title = "바뀐 제목";
        manager.Tracker.Count = 2;
        manager.Hint("둘째 도움말");

        texts = Draw(manager);
        Assert.Contains("바뀐 제목", texts);
        Assert.Contains("퀘스트 (2)", texts);
        Assert.Contains("둘째 도움말", texts);
        Assert.DoesNotContain("처음 제목", texts);
        Assert.DoesNotContain("첫 도움말", texts);
    }

    [Fact]
    public void LabelsKeepTheirOwnStyle()
    {
        var first = new UiLabel("a", new UiRect(0, 0, 10, 10));
        var second = new UiLabel("b", new UiRect(0, 0, 10, 10));

        first.Style.Size = 30;

        Assert.NotSame(first.Style, second.Style);
        Assert.Equal(15f, second.Style.Size);
    }
}
