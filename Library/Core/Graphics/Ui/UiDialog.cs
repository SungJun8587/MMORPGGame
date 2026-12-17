//***************************************************************************
// UiDialog.cs : 확인 대화상자(모달). Enter = 확인, Esc/닫기 단추 = 취소.
// 한 번에 하나만 열리며, 새 대화상자에 밀려난 대화상자는 취소로 처리한다.
//***************************************************************************
using System;

namespace Core.Ui
{
    public sealed class UiDialog : UiWindow
    {
        private readonly Action _yes, _no;
        private bool _resolved;

        private UiDialog(string title, string message, string yesText, Action yes, bool danger, string noText, Action no)
            : base("dialog", title, 340, 150)
        {
            Modal = true; Accent = danger ? unchecked((int)0xFFC8584A) : UiTheme.Accent;
            _yes = yes; _no = no;
            float h = UiTextMetrics.WrappedHeight(message, 13, 300) + 8;
            SetSize(340, UiWindow.TitleH + 20 + h + 20 + 30 + 18);
            Add(new UiLabel(message, new UiRect(20, UiWindow.TitleH + 20, 300, h), new UiTextStyle(13, UiTheme.Text, UiAlign.Left, false, true)));
            float by = Bounds.H - 18 - 30;
            Add(new UiButton(yesText, new UiRect(Bounds.W / 2 - 128, by, 120, 30), Accept) { Style = danger ? UiButtonStyle.Danger : UiButtonStyle.Primary });
            Add(new UiButton(noText, new UiRect(Bounds.W / 2 + 8, by, 120, 30), Decline));
        }

        private void Decline() { if (_resolved) return; _resolved = true; Action n = _no; Close(); if (n != null) n(); }

        private void Accept() { if (_resolved) return; _resolved = true; Action y = _yes; Close(); if (y != null) y(); }

        protected override void OnCloseButton() { Decline(); }

        // 다른 대화상자로 교체됨: 창은 UiManager.Show 가 이미 닫았으므로 응답만 취소로 알린다.
        private void Replaced() { if (_resolved) return; _resolved = true; if (_no != null) _no(); }

        public override bool OnKeyDown(int vk)
        {
            if (vk == 27) { Decline(); return true; }
            if (vk == 13) { Accept(); return true; }
            return false;
        }

        public static UiDialog Confirm(UiManager m, string title, string message, string yesText, Action onYes, bool danger = false, string noText = "취소", Action onNo = null)
        {
            UiDialog d = new UiDialog(title, message, yesText, onYes, danger, noText, onNo);
            UiDialog old = m.Find("dialog") as UiDialog;
            m.Show(d);
            if (old != null) old.Replaced();
            return d;
        }
    }
}
