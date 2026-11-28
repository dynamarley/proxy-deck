using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ProxyDeck
{
    internal sealed class PriorityForm : Form
    {
        readonly Controller controller;
        readonly ListBox accounts = new ListBox();
        readonly CheckBox enabled = new CheckBox();
        readonly Button up = new Button(), down = new Button(), save = new Button(), cancel = new Button();
        readonly Label feedback = new Label();
        bool saving;

        internal PriorityForm(Controller model, IEnumerable<Account> roster)
        {
            controller = model;
            Text = "Proxy Deck · Account priority"; BackColor = Art.Back; ForeColor = Art.Text;
            Font = new Font("Segoe UI", 10); AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(510, 524); FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false; StartPosition = FormStartPosition.CenterScreen;
            var title = new Label { Text = "Account priority", Font = new Font("Segoe UI", 19, FontStyle.Bold), AutoSize = false };
            title.SetBounds(24, 20, 455, 38);
            enabled.Text = "Use my account order"; enabled.Checked = SettingsStore.Current.ManualPriority;
            enabled.SetBounds(26, 67, 452, 29);
            var description = new Label { Text = "On: use the first available account in your order.\nOff: keep your existing weekly quota routing.", ForeColor = Art.Muted };
            description.SetBounds(25, 103, 460, 49);
            accounts.SetBounds(26, 164, 372, 247); accounts.BackColor = Art.Card; accounts.ForeColor = Art.Text;
            accounts.BorderStyle = BorderStyle.FixedSingle; accounts.DrawMode = DrawMode.OwnerDrawFixed;
            accounts.ItemHeight = 60; accounts.IntegralHeight = false;
            var positions = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string id in SettingsStore.Current.AccountOrder)
                if (!positions.ContainsKey(id)) positions.Add(id, positions.Count);
            foreach (var account in roster.Where(account => !String.IsNullOrWhiteSpace(account.Id)).GroupBy(account => account.Id).Select(group => group.First())
                .OrderBy(account => positions.ContainsKey(account.Id) ? positions[account.Id] : Int32.MaxValue).ThenBy(account => account.Id, StringComparer.Ordinal))
                accounts.Items.Add(account);
            accounts.DrawItem += DrawAccount;
            accounts.SelectedIndexChanged += (sender, args) => UpdateButtons();
            up.Text = "↑ Up"; down.Text = "↓ Down";
            up.AccessibleName = "Move account up"; down.AccessibleName = "Move account down";
            up.SetBounds(411, 164, 74, 36); down.SetBounds(411, 210, 74, 36);
            up.Click += (sender, args) => MoveSelected(-1); down.Click += (sender, args) => MoveSelected(1);
            feedback.Text = accounts.Items.Count == 0 ? "Start CLIProxy to load your Codex accounts." : "Unavailable accounts are skipped. New accounts follow your saved list.";
            feedback.SetBounds(26, 423, 458, 42); feedback.ForeColor = Art.Muted; feedback.Font = new Font("Segoe UI", 9);
            save.Text = "Save"; cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel;
            save.SetBounds(370, 474, 115, 34); cancel.SetBounds(246, 474, 112, 34);
            foreach (var button in new[] { up, down, cancel, save })
            {
                button.FlatStyle = FlatStyle.Flat; button.FlatAppearance.BorderColor = Art.Edge;
                button.BackColor = button == save ? Art.Red : Art.Card; button.ForeColor = Art.Text; button.Cursor = Cursors.Hand;
            }
            save.Click += async (sender, args) => await SaveAsync();
            Controls.AddRange(new Control[] { title, enabled, description, accounts, up, down, feedback, save, cancel });
            AcceptButton = save; CancelButton = cancel;
            FormClosing += (sender, args) => { if (saving) args.Cancel = true; };
            if (accounts.Items.Count > 0) accounts.SelectedIndex = 0;
            UpdateButtons();
        }

        internal List<string> OrderedIds { get { return accounts.Items.Cast<Account>().Select(account => account.Id).ToList(); } }
        internal void MoveSelected(int offset)
        {
            int index = accounts.SelectedIndex, target = index + offset;
            if (saving || index < 0 || target < 0 || target >= accounts.Items.Count) return;
            object account = accounts.Items[index];
            accounts.Items.RemoveAt(index); accounts.Items.Insert(target, account); accounts.SelectedIndex = target;
        }
        void UpdateButtons()
        {
            up.Enabled = !saving && accounts.SelectedIndex > 0;
            down.Enabled = !saving && accounts.SelectedIndex >= 0 && accounts.SelectedIndex < accounts.Items.Count - 1;
        }
        void DrawAccount(object sender, DrawItemEventArgs args)
        {
            if (args.Index < 0) return;
            var account = (Account)accounts.Items[args.Index];
            using (var brush = new SolidBrush((args.State & DrawItemState.Selected) != 0 ? Color.FromArgb(32, 49, 48) : Art.Card)) args.Graphics.FillRectangle(brush, args.Bounds);
            float left = args.Bounds.Left + 10, top = args.Bounds.Top + 8, width = args.Bounds.Width - 20;
            Art.Label(args.Graphics, (args.Index + 1) + ".  " + account.Name, left, top, width, 13, Art.Text, true, false);
            string detail = String.IsNullOrWhiteSpace(account.Email) ? account.Id : account.Email + " · " + account.Id;
            Art.Label(args.Graphics, detail, left, top + 24, width, 10, Art.Muted, false, false);
            args.DrawFocusRectangle();
        }
        internal async Task SaveAsync()
        {
            if (saving) return;
            saving = true; save.Enabled = cancel.Enabled = enabled.Enabled = accounts.Enabled = false; UpdateButtons();
            try
            {
                if (enabled.Checked && accounts.Items.Count == 0) throw new InvalidOperationException("Start CLIProxy and load accounts before enabling manual priority.");
                await controller.SetAccountPriorityAsync(enabled.Checked, OrderedIds);
                saving = false; DialogResult = DialogResult.OK; Close();
            }
            catch (Exception error) { feedback.ForeColor = Art.Amber; feedback.Text = Controller.Friendly(error); }
            finally { saving = false; save.Enabled = cancel.Enabled = enabled.Enabled = accounts.Enabled = true; UpdateButtons(); }
        }
        internal void ExportImage(string path)
        {
            StartPosition = FormStartPosition.Manual; Location = new Point(-20000, -20000); Show();
            try { using (var bitmap = new Bitmap(Width, Height)) { DrawToBitmap(bitmap, new Rectangle(Point.Empty, Size)); bitmap.Save(path); } }
            finally { Hide(); }
        }
    }
}
