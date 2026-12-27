using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Game.MapCore;

namespace Game.MapEditor;

/// <summary>Inspect valid snapshots before opening one. Never writes to the original map.</summary>
internal static class RecoveryPicker
{
    private sealed class Entry
    {
        public readonly string Path;
        public readonly MapFile Map;
        public Entry(string path, MapFile map) { Path = path; Map = map; }
        public override string ToString() => System.IO.Path.GetFileName(Path);
    }

    public static MapFile? Show(string originalPath, uint zoneId, string[] candidates)
    {
        if (candidates.Length == 0) return null;
        var valid = new List<Entry>();
        foreach (string candidate in candidates)
        {
            try
            {
                MapFile? map = MapIo.Load(candidate, out _);
                if (map != null && MapRecovery.Valid(map, zoneId)) valid.Add(new Entry(candidate, map));
            }
            catch (Exception ex) { Console.WriteLine("Recovery candidate rejected: " + ex.Message); }
        }
        if (valid.Count == 0) return null;

        using var dialog = new Form
        {
            Text = "Map recovery | 복구본 선택", StartPosition = FormStartPosition.CenterScreen,
            Width = 850, Height = 490, MinimumSize = new Size(680, 390),
            FormBorderStyle = FormBorderStyle.Sizable, MaximizeBox = false,
            BackColor = Color.FromArgb(30, 33, 40), ForeColor = Color.Gainsboro,
            Font = new Font("Malgun Gothic", 9f)
        };
        var header = new Label
        {
            Dock = DockStyle.Top, Height = 68, Padding = new Padding(16, 12, 16, 4),
            Text = "복구 가능한 맵 스냅샷을 선택하세요.\n복구본을 열어도 원본 파일은 자동으로 덮어쓰지 않습니다.",
            ForeColor = Color.White
        };
        var list = new ListView
        {
            Dock = DockStyle.Fill, FullRowSelect = true, MultiSelect = false,
            View = View.Details, HideSelection = false, BackColor = Color.FromArgb(38, 42, 50),
            ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle
        };
        list.Columns.Add("저장 시각", 155);
        list.Columns.Add("Zone", 65);
        list.Columns.Add("맵 크기", 100);
        list.Columns.Add("파일 크기", 100);
        list.Columns.Add("복구 파일", 350);
        foreach (Entry entry in valid)
        {
            // FileInfo construction is not enough: metadata properties can throw if
            // a snapshot is deleted or becomes inaccessible while the picker opens.
            // Read metadata together, so one damaged candidate cannot abort the dialog.
            string fileName;
            string savedAt;
            long fileBytes;
            try
            {
                var info = new FileInfo(entry.Path);
                savedAt = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss");
                fileBytes = info.Length;
                fileName = info.Name;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                Console.WriteLine("Recovery metadata unavailable: " + ex.Message);
                continue;
            }
            var item = new ListViewItem(savedAt);
            item.SubItems.Add(entry.Map.ZoneId.ToString());
            item.SubItems.Add(entry.Map.Width + " × " + entry.Map.Height);
            item.SubItems.Add((fileBytes / 1024d).ToString("N1") + " KB");
            item.SubItems.Add(fileName);
            item.Tag = entry;
            list.Items.Add(item);
        }
        var details = new Label
        {
            Dock = DockStyle.Bottom, Height = 64, Padding = new Padding(16, 6, 16, 6),
            AutoEllipsis = true, ForeColor = Color.Silver,
            Text = "원본: " + originalPath + "\n복구본을 선택하면 상세 경로가 표시됩니다."
        };
        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 54, FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(10, 9, 10, 7), BackColor = Color.FromArgb(35, 38, 46)
        };
        var open = new Button { Text = "선택한 복구본 열기", Width = 160, Height = 30, Enabled = false,
            BackColor = Color.FromArgb(55, 110, 180), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
        var cancel = new Button { Text = "원본으로 계속 / 취소", Width = 170, Height = 30,
            BackColor = Color.FromArgb(65, 69, 78), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
        footer.Controls.Add(cancel);
        footer.Controls.Add(open);
        dialog.Controls.Add(list);
        dialog.Controls.Add(details);
        dialog.Controls.Add(footer);
        dialog.Controls.Add(header);
        Entry? chosen = null;
        list.SelectedIndexChanged += (_, _) =>
        {
            open.Enabled = list.SelectedItems.Count == 1;
            if (open.Enabled && list.SelectedItems[0].Tag is Entry entry)
                details.Text = "복구 파일: " + entry.Path + "\n선택 후 편집기에서 저장하기 전까지 원본은 변경되지 않습니다.";
        };
        open.Click += (_, _) =>
        {
            if (list.SelectedItems.Count != 1 || list.SelectedItems[0].Tag is not Entry entry) return;
            // The candidate can be deleted or replaced while the picker is open.
            // Reload the selected file and validate its zone and structure at the
            // point of confirmation instead of returning a stale in-memory map.
            try
            {
                MapFile? current = MapIo.Load(entry.Path, out string error);
                if (current == null || !MapRecovery.Valid(current, zoneId))
                {
                    MessageBox.Show(dialog,
                        "선택한 복구 파일을 다시 읽거나 검증할 수 없습니다.\n" + error,
                        "복구 파일 확인 실패", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                chosen = new Entry(entry.Path, current);
                dialog.DialogResult = DialogResult.OK;
                dialog.Close();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is System.Text.Json.JsonException || ex is ArgumentException)
            {
                MessageBox.Show(dialog, "복구 파일을 다시 읽지 못했습니다.\n" + ex.Message,
                    "복구 파일 확인 실패", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        list.DoubleClick += (_, _) => { if (open.Enabled) open.PerformClick(); };
        cancel.Click += (_, _) => { dialog.DialogResult = DialogResult.Cancel; dialog.Close(); };
        dialog.CancelButton = cancel;
        dialog.AcceptButton = open;
        if (list.Items.Count == 0) return null;
        list.Items[0].Selected = true;
        return dialog.ShowDialog() == DialogResult.OK ? chosen?.Map : null;
    }
}
