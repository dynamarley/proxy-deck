using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace ProxyDeck
{
    internal static class PriorityVerification
    {
        internal static void Run(List<string> passed)
        {
            Exception failure = null;
            var thread = new Thread(() =>
            {
                var previous = SettingsStore.Current.Copy();
                try
                {
                    SettingsStore.Current.ManualPriority = false;
                    SettingsStore.Current.AccountOrder = new List<string> { "b", "a" };
                    var roster = new[] { new Account { Id = "a", Name = "First account" }, new Account { Id = "b", Name = "Second account" } };
                    using (var model = new Controller())
                    {
                        using (var canceled = new PriorityForm(model, roster))
                        {
                            if (!canceled.OrderedIds.SequenceEqual(new[] { "b", "a" })) throw new Exception("Editor did not load the saved order.");
                            canceled.MoveSelected(1);
                            if (!canceled.OrderedIds.SequenceEqual(new[] { "a", "b" })) throw new Exception("Move down did not change the actual account order.");
                            canceled.DialogResult = DialogResult.Cancel;
                        }
                        if (!SettingsStore.Current.AccountOrder.SequenceEqual(new[] { "b", "a" })) throw new Exception("Canceled editor changed preferences.");
                        passed.Add("priority editor moves actual accounts and Cancel preserves saved preferences");
                        using (var editor = new PriorityForm(model, roster))
                        {
                            editor.MoveSelected(-1);
                            if (editor.OrderedIds[0] != "b") throw new Exception("Move up crossed the first-account boundary.");
                            editor.MoveSelected(1);
                            editor.Controls.OfType<CheckBox>().Single().Checked = true;
                            editor.SaveAsync().GetAwaiter().GetResult();
                            if (editor.DialogResult != DialogResult.OK) throw new Exception("Editor Save did not finish.");
                        }
                        var saved = SettingsStore.Load();
                        if (!saved.ManualPriority || !saved.AccountOrder.SequenceEqual(new[] { "a", "b" })) throw new Exception("Editor did not persist its reordered credentials while stopped.");
                        if (model.View.Accounts.Count != 0 || model.View.ReadAt.HasValue) throw new Exception("Editor populated the quota snapshot.");
                        passed.Add("priority editor Save persists toggle and order while stopped without loading quota snapshots");
                        using (var panel = new DeckForm(model) { Preview = true })
                        {
                            panel.ActivateAsync("priority").GetAwaiter().GetResult();
                            if (SettingsStore.Load().ManualPriority) throw new Exception("Panel switch did not turn priority off.");
                            panel.ActivateAsync("priority").GetAwaiter().GetResult();
                            if (!SettingsStore.Load().ManualPriority) throw new Exception("Panel switch did not turn priority back on.");
                            bool opened = false; panel.PriorityRequested += () => opened = true;
                            panel.ActivateAsync("priority-order").GetAwaiter().GetResult();
                            if (!opened) throw new Exception("Panel order control did not request the editor.");
                        }
                        passed.Add("compact panel priority switch and Edit order control work through actual click handlers");
                    }
                }
                catch (Exception error) { failure = error; }
                finally { SettingsStore.Save(previous); }
            });
            thread.SetApartmentState(ApartmentState.STA); thread.Start();
            if (!thread.Join(15000)) throw new Exception("Priority control verification timed out.");
            if (failure != null) throw failure;
        }
    }
}
