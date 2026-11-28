using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace ProxyDeck
{
    internal static class Verification
    {
        sealed class TestFleet : HttpMessageHandler
        {
            internal readonly Dictionary<string, object> Root = Json.Parse("{\"accounts\":[],\"settings\":{\"handle_enabled\":false,\"enable_usage_feedback\":false,\"enable_reset_probe\":true,\"retry_enabled\":false,\"custom_field\":\"preserve\"}}");
            internal int Patches, Puts, Refreshes;
            internal bool FailPatch;
            internal int FailPatchAt;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
            {
                string path = request.RequestUri.AbsolutePath;
                object result = Root;
                if (path.EndsWith("/auth-files")) result = new { files = new object[0] };
                else if (path.EndsWith("/refresh")) { Refreshes++; result = new { ok = true }; }
                else if (request.Method.Method == "PATCH")
                {
                    if (FailPatch || FailPatchAt == Patches + 1)
                    { FailPatchAt = 0; return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); }
                    var patch = Json.Parse(await request.Content.ReadAsStringAsync());
                    if (patch.Count != 2 || !patch.ContainsKey("auth_id") || !patch.ContainsKey("scheduler_priority")) throw new InvalidOperationException("Routing must only patch plugin priority.");
                    var account = Json.Items(Root["accounts"]).Select(Json.Map).Single(a => Json.Str(a, "auth_id") == Json.Str(patch, "auth_id"));
                    account["scheduler_priority"] = patch["scheduler_priority"]; Patches++;
                    result = new { ok = true };
                }
                else if (path.EndsWith("/settings"))
                {
                    if (request.Method == HttpMethod.Put) { Root["settings"] = Json.Parse(await request.Content.ReadAsStringAsync()); Puts++; }
                    result = Root["settings"];
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new JavaScriptSerializer().Serialize(result)) };
            }
        }

        static Dictionary<string, object> WeeklyAccount(string id, double remaining)
        {
            return Json.Parse(new JavaScriptSerializer().Serialize(new { auth_id = id, scheduler_priority = 0, cpa_priority = 0, available = true,
                alias = "Keep alias", long_window = new { kind = "weekly", remaining_percent = remaining, reset_at = DateTimeOffset.UtcNow.AddDays(3).ToString("o") } }));
        }

        static async Task VerifyWeeklyRouting(List<string> passed)
        {
            var high = WeeklyAccount("high", 97); var low = WeeklyAccount("low", 40); var third = WeeklyAccount("third", 23);
            // Earlier reset used to outrank remaining percentage in Fleet's default pressure sort.
            Json.Map(low["long_window"])["reset_at"] = DateTimeOffset.UtcNow.AddHours(1).ToString("o");
            Check(Controller.WeeklyPriority(high, DateTimeOffset.UtcNow) > Controller.WeeklyPriority(low, DateTimeOffset.UtcNow), "weekly remaining quota outranks an earlier reset", passed);
            var invalid = WeeklyAccount("invalid", 101);
            Check(Controller.WeeklyPriority(invalid, DateTimeOffset.UtcNow) == 0, "invalid quota is never treated as full", passed);
            Json.Map(invalid["long_window"])["remaining_percent"] = "NaN";
            Check(Controller.WeeklyPriority(invalid, DateTimeOffset.UtcNow) == 0, "non-finite quota cannot corrupt routing", passed);
            invalid = WeeklyAccount("invalid", 100); Json.Map(invalid["long_window"])["reset_at"] = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("o");
            Check(Controller.WeeklyPriority(invalid, DateTimeOffset.UtcNow) == 0, "expired quota waits for fresh evidence", passed);
            invalid = WeeklyAccount("invalid", 100); Json.Map(invalid["long_window"])["kind"] = "monthly";
            Check(Controller.WeeklyPriority(invalid, DateTimeOffset.UtcNow) == 0, "monthly windows are not mislabeled as weekly", passed);
            var fake = new TestFleet(); fake.Root["accounts"] = new object[] { high, low, third };
            SettingsStore.Current.PreferWeeklyQuota = true;
            using (var model = new Controller(handler: fake))
            {
                await model.RefreshAsync(false, false);
                var settings = Json.Map(fake.Root["settings"]);
                Check(model.View.Error.Length == 0 && fake.Patches == 3 && fake.Puts == 1 && Json.Bool(settings, "handle_enabled"), "quota poll patches every account before enabling Fleet routing", passed);
                Check(Json.Bool(settings, "enable_reset_probe") && !Json.Bool(settings, "retry_enabled") && Json.Str(settings, "custom_field") == "preserve" && Json.Str(high, "alias") == "Keep alias" && Json.Str(high, "cpa_priority") == "0", "routing preserves warmup, retries, account metadata and CPA priority", passed);
                await model.RefreshAsync(false, false);
                Check(fake.Patches == 3 && fake.Puts == 1, "unchanged quota polling performs no writes", passed);
                Json.Map(high["long_window"])["remaining_percent"] = 29;
                await model.RefreshAsync(false, false);
                Check(fake.Patches == 5 && Convert.ToInt32(low["scheduler_priority"]) > Convert.ToInt32(high["scheduler_priority"]), "a lead above ten points switches priority to the fuller account", passed);
                Check(SettingsStore.Load().WeeklyPreferredAccount == "low", "confirmed active preference survives a settings reload", passed);
                Json.Map(low["long_window"])["remaining_percent"] = 10;
                await model.RefreshAsync(false, false, false);
                Check(fake.Patches == 5, "diagnostic quota reads never update routing", passed);
                SettingsStore.Current.PreferWeeklyQuota = false;
                await model.RefreshAsync(false, false);
                Check(fake.Patches == 5, "routing opt-out stops automatic priority updates", passed);
                await model.ApplyFleetSettingsAsync();
                Check(!Json.Bool(Json.Map(fake.Root["settings"]), "handle_enabled"), "applying routing opt-out disables the Fleet scheduler", passed);
                SettingsStore.Current.PreferWeeklyQuota = true;
                fake.FailPatch = true;
                await model.RefreshAsync(false, false);
                Check(model.View.Error.Length > 0 && !Json.Bool(Json.Map(fake.Root["settings"]), "handle_enabled"), "failed priority writes do not enable routing with incomplete priorities", passed);
                Check(SettingsStore.Load().WeeklyPreferredAccount == "low", "failed writes preserve the last confirmed active preference", passed);
            }
            SettingsStore.Current.PreferWeeklyQuota = false;
        }

        static async Task VerifyStableWeeklyRouting(List<string> passed)
        {
            var a = WeeklyAccount("a", 43); var b = WeeklyAccount("b", 46); var c = WeeklyAccount("c", 41);
            var fake = new TestFleet(); fake.Root["accounts"] = new object[] { a, b, c }; fake.Root["last_selected"] = "b";
            SettingsStore.Current.PreferWeeklyQuota = true; SettingsStore.Current.WeeklyPreferredAccount = "";
            using (var model = new Controller(handler: fake))
            {
                await model.RefreshAsync(false, false);
                Check(SettingsStore.Load().WeeklyPreferredAccount == "b" && Convert.ToInt32(b["scheduler_priority"]) == Controller.ActiveWeeklyPriority, "43/46/41 starts on the active 46-percent account", passed);
                Json.Map(b["long_window"])["remaining_percent"] = 42;
                await model.RefreshAsync(false, false);
                Json.Map(b["long_window"])["remaining_percent"] = 40;
                await model.RefreshAsync(false, false);
                Check(SettingsStore.Load().WeeklyPreferredAccount == "b" && Convert.ToInt32(b["scheduler_priority"]) > Convert.ToInt32(a["scheduler_priority"]) && fake.Patches == 3, "46 to 42 to 40 does not hop between nearby accounts or rewrite the active pin", passed);
                Json.Map(b["long_window"])["remaining_percent"] = 33;
                await model.RefreshAsync(false, false);
                Check(SettingsStore.Load().WeeklyPreferredAccount == "b", "exactly ten percentage points retains the active account", passed);
                // Exhaustion must win even when Fleet's availability flag briefly lags.
                b["five_hour"] = new { remaining_percent = 0, exhausted = true };
                await model.RefreshAsync(false, false);
                Check(SettingsStore.Load().WeeklyPreferredAccount == "a" && Convert.ToInt32(a["scheduler_priority"]) == Controller.ActiveWeeklyPriority, "five-hour exhaustion switches to the best usable account", passed);
                b["five_hour"] = new { remaining_percent = 100 };
                Json.Map(b["long_window"])["remaining_percent"] = 46;
                await model.RefreshAsync(false, false);
                Check(SettingsStore.Load().WeeklyPreferredAccount == "a", "a reset near-equal account does not steal the current account's session", passed);
            }
            // A new Controller models restarting the app with the persisted preference.
            var restarted = new TestFleet(); restarted.Root["accounts"] = new object[] { a, b, c }; restarted.Root["last_selected"] = "b";
            SettingsStore.Current = SettingsStore.Load();
            using (var model = new Controller(handler: restarted))
            {
                await model.RefreshAsync(false, false);
                Check(SettingsStore.Load().WeeklyPreferredAccount == "a", "restart retains the confirmed account despite a fuller nearby account", passed);
                a["available"] = false;
                await model.RefreshAsync(false, false);
                Check(SettingsStore.Load().WeeklyPreferredAccount == "b", "an unavailable active account cannot block failover", passed);
                b["auth_failure"] = true;
                await model.RefreshAsync(false, false);
                Check(SettingsStore.Load().WeeklyPreferredAccount == "c", "authentication failure releases the active preference", passed);
                restarted.Root["accounts"] = new object[0];
                await model.RefreshAsync(false, false);
                Check(SettingsStore.Load().WeeklyPreferredAccount == "", "removed accounts release the saved preference", passed);
            }
        }

        static async Task VerifyManualPriority(List<string> passed)
        {
            var weekly = WeeklyAccount("weekly", 95);
            var first = WeeklyAccount("first", 20);
            var last = WeeklyAccount("last", 40);
            var newcomer = WeeklyAccount("new", 90);
            var fake = new TestFleet(); fake.Root["accounts"] = new object[] { weekly, last, first, newcomer };
            SettingsStore.Current.PreferWeeklyQuota = true;
            SettingsStore.Current.ManualPriority = true;
            SettingsStore.Current.AccountOrder = new List<string> { "removed", "first", "last", "weekly" };
            using (var model = new Controller(handler: fake))
            {
                await model.RefreshAsync(false, false, true, false);
                Check(model.View.Error.Length == 0, "manual routing request succeeds: " + model.View.Error, passed);
                Check(Convert.ToInt32(first["scheduler_priority"]) > Convert.ToInt32(last["scheduler_priority"]) &&
                    Convert.ToInt32(last["scheduler_priority"]) > Convert.ToInt32(weekly["scheduler_priority"]) &&
                    Convert.ToInt32(weekly["scheduler_priority"]) > Convert.ToInt32(newcomer["scheduler_priority"]),
                    "manual order overrides weekly percentages and ranks new accounts after listed accounts", passed);
                Check(model.View.Accounts.Count == 0 && !model.View.ReadAt.HasValue,
                    "manual routing maintenance does not publish quota snapshots", passed);
                first["available"] = false;
                await model.RefreshAsync(false, false, true, false);
                Check(Convert.ToInt32(last["scheduler_priority"]) > Convert.ToInt32(weekly["scheduler_priority"]),
                    "manual fallback priorities retain the saved order between maintenance polls", passed);
                first["available"] = true;
                await model.RefreshAsync(false, false, true, false);
                Check(Convert.ToInt32(first["scheduler_priority"]) > Convert.ToInt32(last["scheduler_priority"]),
                    "a recovered first account regains its manual priority", passed);
                first["five_hour"] = new { remaining_percent = 0, exhausted = true };
                await model.RefreshAsync(false, false, true, false);
                Check(Convert.ToInt32(first["scheduler_priority"]) < Convert.ToInt32(last["scheduler_priority"]),
                    "manual priority cannot pin an exhausted account even when availability lags", passed);
                first["five_hour"] = new { remaining_percent = 100 };
                first["auth_failure"] = true;
                await model.RefreshAsync(false, false, true, false);
                Check(Convert.ToInt32(first["scheduler_priority"]) < Convert.ToInt32(last["scheduler_priority"]),
                    "manual priority skips authentication failures", passed);
                first["auth_failure"] = false;
                SettingsStore.Current.ManualPriority = false;
                await model.RefreshAsync(false, false, true, false);
                Check(Convert.ToInt32(weekly["scheduler_priority"]) > Convert.ToInt32(first["scheduler_priority"]) &&
                    Convert.ToInt32(weekly["scheduler_priority"]) > Convert.ToInt32(last["scheduler_priority"]),
                    "disabling manual priority immediately restores weekly quota routing", passed);
                var snapshot = model.View.Accounts; var readAt = model.View.ReadAt;
                await model.SetAccountPriorityAsync(true, new[] { "last", "first", "weekly" });
                Check(SettingsStore.Load().ManualPriority && SettingsStore.Load().AccountOrder.SequenceEqual(new[] { "last", "first", "weekly" }) &&
                    Convert.ToInt32(last["scheduler_priority"]) > Convert.ToInt32(first["scheduler_priority"]),
                    "saving manual priority immediately applies and persists the order", passed);
                var editorAccounts = await model.ReadPriorityAccountsAsync();
                Check(editorAccounts.Count == 4 && Object.ReferenceEquals(snapshot, model.View.Accounts) && model.View.ReadAt == readAt && fake.Refreshes == 0,
                    "editing order reads local Codex names without refreshing quotas or publishing snapshots", passed);
                fake.FailPatchAt = fake.Patches + 2;
                bool rejected = false;
                try { await model.SetAccountPriorityAsync(true, new[] { "weekly", "first", "last" }); }
                catch (Exception) { rejected = true; }
                Check(rejected && SettingsStore.Load().AccountOrder[0] == "last" &&
                    Convert.ToInt32(last["scheduler_priority"]) > Convert.ToInt32(first["scheduler_priority"]) &&
                    Convert.ToInt32(first["scheduler_priority"]) > Convert.ToInt32(weekly["scheduler_priority"]),
                    "a partially failed priority save restores previous ranks and preserves saved order", passed);
                await model.SetAccountPriorityAsync(false, SettingsStore.Current.AccountOrder);
                Check(!SettingsStore.Load().ManualPriority && SettingsStore.Load().AccountOrder[0] == "last" &&
                    Convert.ToInt32(weekly["scheduler_priority"]) > Convert.ToInt32(last["scheduler_priority"]),
                    "switching manual priority off preserves the saved order and restores weekly routing immediately", passed);
                SettingsStore.Current.PreferWeeklyQuota = false;
                await model.SetAccountPriorityAsync(true, new[] { "first", "last" });
                await model.SetAccountPriorityAsync(false, SettingsStore.Current.AccountOrder);
                Check(!Json.Bool(Json.Map(fake.Root["settings"]), "handle_enabled") &&
                    Json.Items(fake.Root["accounts"]).Select(Json.Map).All(account => Json.Str(account, "scheduler_priority") == "0"),
                    "disabling both routing policies clears manual priorities and restores ordinary Fleet behavior", passed);
            }
            SettingsStore.Current.ManualPriority = false;
            SettingsStore.Current.AccountOrder.Clear();
            SettingsStore.Save(SettingsStore.Current);
            SettingsStore.Current = SettingsStore.Load();
            using (var stopped = new Controller())
            {
                var roster = await stopped.ReadPriorityAccountsAsync();
                Check(roster.Count == 4 && roster.Any(account => account.Id == "new") && !stopped.View.ProxyReady &&
                    stopped.View.Accounts.Count == 0 && !stopped.View.ReadAt.HasValue,
                    "stopped editor retains discovered accounts across restart before an order is saved without loading quotas", passed);
            }
            SettingsStore.Current.PreferWeeklyQuota = false;
        }

        static async Task VerifyManualQuotaDisplay(List<string> passed)
        {
            var a = WeeklyAccount("a", 97); var b = WeeklyAccount("b", 40);
            a["reset_credits_available_count"] = 2;
            b["reset_credits_available_count"] = 0;
            var fake = new TestFleet(); fake.Root["accounts"] = new object[] { a, b };
            SettingsStore.Current.PreferWeeklyQuota = true; SettingsStore.Current.WeeklyPreferredAccount = "";
            using (var model = new Controller(handler: fake))
            {
                await model.RefreshAsync(false, false, true, false);
                Check(model.View.Accounts.Count == 0 && !model.View.ReadAt.HasValue && fake.Refreshes == 0 && model.View.ProxyReady,
                    "startup maintenance leaves quota display empty without requesting a fresh quota", passed);
                await model.RefreshAsync(true, false);
                var snapshot = model.View.Accounts; var readAt = model.View.ReadAt;
                Check(snapshot[0].SupportsManualResets && snapshot[0].ManualResets == 2 && snapshot[1].ManualResets == 0,
                    "manual reset credits distinguish available rights from zero", passed);
                Check(!Account.ParseManualResets(Json.Parse("{}")).HasValue && !Account.ParseManualResets(Json.Parse("{\"reset_credits_available_count\":-1}")).HasValue &&
                    !Account.ParseManualResets(Json.Parse("{\"reset_credits_available_count\":1.5}")).HasValue && !new Account().SupportsManualResets,
                    "missing or invalid manual reset counts stay unknown and other providers do not claim support", passed);
                Check(snapshot.Count == 2 && snapshot[0].Long.Remaining == 97 && readAt.HasValue && fake.Refreshes == 1,
                    "explicit Refresh loads account limits and requests fresh quota", passed);
                Json.Map(a["long_window"])["remaining_percent"] = 20;
                a["reset_credits_available_count"] = 1;
                await model.RefreshAsync(false, false, true, false);
                Check(Object.ReferenceEquals(snapshot, model.View.Accounts) && model.View.ReadAt == readAt && model.View.Accounts[0].Long.Remaining == 97 && fake.Refreshes == 1,
                    "background maintenance cannot replace percentages or snapshot time", passed);
                Check(model.View.Accounts[0].ManualResets == 2, "background maintenance preserves the displayed manual reset count", passed);
                Check(SettingsStore.Load().WeeklyPreferredAccount == "b" && Convert.ToInt32(b["scheduler_priority"]) == Controller.ActiveWeeklyPriority,
                    "manual display mode preserves automatic routing using current background evidence", passed);
                await model.RefreshAsync(true, false);
                Check(model.View.Accounts[0].Long.Remaining == 20 && !Object.ReferenceEquals(snapshot, model.View.Accounts) && fake.Refreshes == 1,
                    "a second explicit Refresh publishes current data while retaining the one-minute upstream throttle", passed);
                Check(model.View.Accounts[0].ManualResets == 1, "explicit Refresh updates the displayed manual reset count", passed);
            }
        }

        // A separate tailnet cannot be provisioned in CI. Exercise the real controller
        // and settings persistence with a stateful Tailscale boundary, never the host service.
        sealed class TestNetwork
        {
            internal bool Owned, PageOwned, ForeignPage, ForeignRoot, FailRemove, FailStart, Running = true;
            internal int Stops, PendingStatuses;
            internal readonly List<string> Commands = new List<string>();
            internal Task Service(bool running)
            {
                if (running && FailStart) throw new InvalidOperationException("Simulated service start failure.");
                Running = running; if (!running) Stops++;
                return Task.FromResult(0);
            }
            internal Task<string> Run(string exe, string args, int timeout)
            {
                Commands.Add(args);
                if (args == "status --json")
                {
                    string state = PendingStatuses > 0 ? "Starting" : Running ? "Running" : "Stopped";
                    if (PendingStatuses > 0) PendingStatuses--;
                    return Task.FromResult("{\"BackendState\":\"" + state + "\",\"Self\":{\"DNSName\":\"test-node.example.ts.net.\"}}");
                }
                if (args == "serve status --json")
                {
                    var handlers = new Dictionary<string, object> { { "/other", new { Proxy = "http://127.0.0.1:9999" } } };
                    if (Owned || ForeignRoot) handlers["/"] = new { Proxy = ForeignRoot ? "http://127.0.0.1:9998" : Paths.Api };
                    if (PageOwned || ForeignPage) handlers[PhoneDashboard.Path] = new { Proxy = ForeignPage ? "http://127.0.0.1:9997" : PhoneDashboard.Target };
                    var web = new Dictionary<string, object> { { "test-node.example.ts.net:" + SettingsStore.Current.Port, new { Handlers = handlers } } };
                    return Task.FromResult(new JavaScriptSerializer().Serialize(new { Web = web }));
                }
                if (args.EndsWith(" --set-path=/ off", StringComparison.Ordinal))
                {
                    if (FailRemove) throw new InvalidOperationException("Simulated Serve update failure.");
                    Owned = false; return Task.FromResult("");
                }
                if (args == "serve --bg --yes --https=" + SettingsStore.Current.Port + " " + Paths.Api) { Owned = true; return Task.FromResult(""); }
                if (args == "serve --bg --yes --https=" + SettingsStore.Current.Port + " --set-path=" + PhoneDashboard.Path + " " + PhoneDashboard.Target) { PageOwned = true; return Task.FromResult(""); }
                if (args == "serve --bg --yes --https=" + SettingsStore.Current.Port + " --set-path=" + PhoneDashboard.Path + " off")
                {
                    if (FailRemove) throw new InvalidOperationException("Simulated page removal failure.");
                    PageOwned = false; return Task.FromResult("");
                }
                throw new InvalidOperationException("Unexpected Tailscale command in verification.");
            }
        }
        static void Check(bool result, string scenario, List<string> passed)
        { if (!result) throw new InvalidOperationException("Verification failed: " + scenario); passed.Add(scenario); }
        static void VerifyApiPort(List<string> passed)
        {
            var other = new TcpListener(IPAddress.Parse("127.0.0.2"), 0);
            other.ExclusiveAddressUse = true; other.Start();
            try
            {
                int port = ((IPEndPoint)other.LocalEndpoint).Port;
                Check(System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(p => p.Port == port),
                    "port regression fixture reproduces an existing listener on a different address", passed);
                Controller.EnsureApiPortAvailable(port);
                Check(true, "a listener on another address does not block the loopback API port", passed);
                var local = new TcpListener(IPAddress.Loopback, port); local.ExclusiveAddressUse = true; local.Start();
                try
                {
                    bool rejected = false;
                    try { Controller.EnsureApiPortAvailable(port); } catch (InvalidOperationException) { rejected = true; }
                    Check(rejected, "an occupied loopback API endpoint is still rejected", passed);
                }
                finally { local.Stop(); }
                Controller.EnsureApiPortAvailable(port);
                Check(true, "released loopback ports can be used while the other-address listener remains running", passed);
            }
            finally { other.Stop(); }
            var wildcard = new TcpListener(IPAddress.Any, 0); wildcard.ExclusiveAddressUse = true; wildcard.Start();
            try
            {
                bool rejected = false;
                try { Controller.EnsureApiPortAvailable(((IPEndPoint)wildcard.LocalEndpoint).Port); } catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "a wildcard listener that occupies loopback is still rejected", passed);
            }
            finally { wildcard.Stop(); }
        }
        internal static async Task<int> Run(string output, bool integration)
        {
            var passed = new List<string>(); string error = "";
            string originalRoot = SettingsStore.DataRoot; var original = SettingsStore.Current;
            string testRoot = Path.Combine(Path.GetTempPath(), "ProxyDeck-tests-" + Guid.NewGuid().ToString("N"));
            Controller controller = null;
            try
            {
                SettingsStore.DataRoot = testRoot; SettingsStore.Current = new AppSettings { ProxyDirectory = Path.Combine(testRoot, "CLI Proxy Unicode \u03A9") };
                Directory.CreateDirectory(testRoot);
                VerifyApiPort(passed);
                await ClaudeVerification.Run(testRoot, passed);
                string sample = "config-version: 8\nserver:\n  host: \"localhost\"\n  port: 1234\nplugins:\n  enabled: false\n  configs:\n    other:\n      enabled: true\n# end\n";
                string edited = ConfigEditor.Set(sample, new[] { "plugins", "configs", "codex-fleet-manager", "enabled" }, "true");
                edited = ConfigEditor.Set(edited, new[] { "plugins", "enabled" }, "true");
                Check(edited.Contains("    other:\n      enabled: true") && edited.Contains("    codex-fleet-manager:\n      enabled: true") && edited.Contains("  port: 1234"), "preserves unrelated YAML and adds nested plugin settings", passed);
                Check(ConfigEditor.Set(edited, new[] { "plugins", "enabled" }, "true") == edited, "configuration edit is idempotent", passed);
                bool rejected = false;
                try { ConfigEditor.Set("plugins: {enabled: false}\n", new[] { "plugins", "enabled" }, "true"); } catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "unsupported flow YAML rejected before writes", passed);
                rejected = false;
                try { ConfigEditor.Set("plugins:\n  enabled: false\n  enabled: true\n", new[] { "plugins", "enabled" }, "true"); } catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "ambiguous duplicate YAML keys rejected", passed);
                string samePort = "config-version: 8\r\nserver:\r\n  port: 8317 # keep this comment\r\n";
                Check(Provisioner.ConfigureExistingPort(samePort, 8317) == samePort, "unchanged v8 port preserves inline comments and line endings", passed);
                string legacy = "port: 8317 # existing API\nplugins:\n  enabled: true\n";
                Check(Provisioner.ConfigureExistingPort(legacy, 8317) == legacy, "matching legacy port leaves the configuration unchanged", passed);
                rejected = false;
                try { Provisioner.ConfigureExistingPort(legacy, 8318); } catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "legacy port mismatch is rejected before installation changes", passed);
                rejected = false;
                try { Provisioner.ConfigureExistingPort("port: {invalid: 8317}\n", 8317); } catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "unreadable legacy port is rejected without guessing", passed);
                rejected = false;
                try { Downloads.SafeEntry(testRoot, "../outside.exe"); } catch (InvalidDataException) { rejected = true; }
                Check(rejected, "archive traversal blocked", passed);
                string secret = SettingsStore.NewKey(), protectedKey = SettingsStore.Protect(secret);
                Check(protectedKey != secret && SettingsStore.Unprotect(protectedKey) == secret, "management key encrypted with per-user DPAPI", passed);
                var options = SettingsStore.Current.Copy();
                options.ProtectedManagementKey = protectedKey;
                SettingsStore.Current = options.Copy();
                await VerifyWeeklyRouting(passed);
                await VerifyManualPriority(passed);
                PriorityVerification.Run(passed);
                await VerifyStableWeeklyRouting(passed);
                await VerifyManualQuotaDisplay(passed);
                SettingsStore.Save(options); Check(!SettingsStore.Load().UseTailscale && !SettingsStore.Load().AutoWarm, "fresh installation defaults to local mode and no warmup", passed);
                string generated = Provisioner.NewConfig(options, secret, SettingsStore.NewKey(), Path.Combine(options.ProxyDirectory, "plugins"));
                Check(generated.Contains("allow-remote: false") && generated.Contains("enable_reset_probe: false") && generated.Contains("handle_enabled: false"), "new proxy starts loopback-only with passive Fleet settings", passed);
                File.WriteAllText(Path.Combine(testRoot, "tampered.zip"), "tampered");
                Check(!Downloads.Verify(Path.Combine(testRoot, "tampered.zip"), Catalog.Fleet.Sha256), "tampered dependency rejected", passed);
                rejected = false;
                try { await ServiceSetup.VerifySignature(Path.Combine(testRoot, "tampered.zip")); } catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "unsigned Tailscale installer rejected before elevation or execution", passed);
                if (File.Exists(Paths.Tailscale)) { await ServiceSetup.VerifySignature(Paths.Tailscale); Check(true, "official installed Tailscale publisher recognized", passed); }
                if (integration)
                {
                    var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); options.Port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
                    await Provisioner.InstallAsync(options, s => { }, CancellationToken.None);
                    SettingsStore.Save(options);
                    Check(File.Exists(Path.Combine(options.ProxyDirectory, "cli-proxy-api.exe")), "official CLIProxy download verified and installed in a Unicode path", passed);
                    var network = new TestNetwork();
                    // A separate address models Serve starting before CLIProxy on
                    // the same port, without touching the real Tailscale service.
                    var serveListener = new TcpListener(IPAddress.Parse("127.0.0.2"), options.Port);
                    serveListener.ExclusiveAddressUse = true; serveListener.Start();
                    try
                    {
                        controller = new Controller(network.Run, network.Service); await controller.StartAsync();
                        Check(controller.View.Ready && controller.View.Error.Length == 0,
                            "CLIProxy cold-starts while another address already listens on the same port", passed);
                    }
                    finally { serveListener.Stop(); }
                    Check(controller.View.Ready && controller.View.Error.Length == 0 && controller.View.Accounts.Count == 0, "clean local proxy starts without Tailscale or logged-in accounts", passed);
                    using (var client = new HttpClient(new HttpClientHandler { UseProxy = false }))
                    {
                        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", controller.ManagementKey());
                        var settings = Json.Parse(await client.GetStringAsync(Paths.Api + Paths.Fleet + "/settings"));
                        Check(!Json.Bool(settings, "enable_reset_probe") && !Json.Bool(settings, "handle_enabled") && !Json.Bool(settings, "retry_enabled"), "actual Fleet settings keep warmup and routing disabled", passed);
                        await controller.SetWarmupAsync(true);
                        settings = Json.Parse(await client.GetStringAsync(Paths.Api + Paths.Fleet + "/settings"));
                        Check(Json.Bool(settings, "enable_reset_probe") && Json.Str(settings, "refresh_after_reset_delay") == "1m0s" && !Json.Bool(settings, "probe_on_provisional_roster"), "opt-in warmup applies recommended reset delay through the actual API", passed);
                        Check(controller.View.Warmup && SettingsStore.Load().AutoWarm, "Auto Warm toggle persists its confirmed enabled state", passed);
                        var valid = SettingsStore.Current.Copy(); var invalid = valid.Copy(); invalid.ProtectedManagementKey = SettingsStore.Protect(SettingsStore.NewKey()); SettingsStore.Save(invalid);
                        rejected = false;
                        try { await controller.SetWarmupAsync(false); } catch (AuthException) { rejected = true; }
                        Check(rejected && controller.View.Warmup && SettingsStore.Load().AutoWarm && !controller.View.Busy, "failed Auto Warm request does not persist a false off state or leave controls busy", passed);
                        SettingsStore.Save(valid); controller.AllowAuthRetry();
                        await controller.SetWarmupAsync(false);
                        settings = Json.Parse(await client.GetStringAsync(Paths.Api + Paths.Fleet + "/settings"));
                        Check(!Json.Bool(settings, "enable_reset_probe") && !SettingsStore.Load().AutoWarm, "warmup can be disabled and the choice survives settings reload", passed);
                        int proxyId = Controller.MatchingProcesses(Paths.ProxyExe).Select(process => { int id = process.Id; process.Dispose(); return id; }).Single();
                        network.PendingStatuses = 2; await controller.SetTailscaleAsync(true);
                        Check(SettingsStore.Load().UseTailscale && controller.View.NetworkReady && network.Owned && network.PageOwned && network.PendingStatuses == 0, "Tailscale toggle waits for backend startup and configures the combined phone page", passed);
                        using (var page = await client.GetAsync(PhoneDashboard.Target))
                            Check(page.IsSuccessStatusCode && (await page.Content.ReadAsStringAsync()).Contains("Codex and Claude"), "phone listener serves the embedded multi-provider page", passed);
                        using (var rejectedPage = await client.PostAsync(PhoneDashboard.Target, new StringContent("test")))
                            Check(rejectedPage.StatusCode == HttpStatusCode.MethodNotAllowed, "phone listener rejects write requests instead of proxying them", passed);
                        await controller.SetTailscaleAsync(false);
                        Check(!SettingsStore.Load().UseTailscale && !network.Owned && !network.PageOwned && network.Stops == 0 && network.Running, "shared Tailscale toggle removes only app access and leaves the service running", passed);
                        options = SettingsStore.Current; options.ExclusiveTailscale = true; SettingsStore.Save(options);
                        await controller.SetTailscaleAsync(true); await controller.SetTailscaleAsync(false);
                        Check(network.Stops == 1 && !network.Running && SettingsStore.Load().ExclusiveTailscale, "exclusive Tailscale toggle stops the service and preserves the on-demand preference", passed);
                        options = SettingsStore.Current; options.ExclusiveTailscale = false; SettingsStore.Save(options);
                        await controller.SetTailscaleAsync(true); network.FailRemove = true; rejected = false;
                        try { await controller.SetTailscaleAsync(false); } catch (InvalidOperationException) { rejected = true; }
                        Check(rejected && SettingsStore.Load().UseTailscale && network.Owned && !controller.View.Busy, "failed Tailscale disable does not claim or persist that access is off", passed);
                        network.FailRemove = false; await controller.SetTailscaleAsync(false);
                        network.FailStart = true; rejected = false;
                        try { await controller.SetTailscaleAsync(true); } catch (InvalidOperationException) { rejected = true; }
                        Check(rejected && !SettingsStore.Load().UseTailscale && !controller.View.Busy, "failed Tailscale enable preserves the previous disabled preference", passed);
                        network.FailStart = false; network.ForeignRoot = true; rejected = false;
                        try { await controller.SetTailscaleAsync(true); } catch (NetworkSetupException) { rejected = true; }
                        Check(rejected && network.ForeignRoot && !network.Owned && !SettingsStore.Load().UseTailscale, "Tailscale enable refuses to replace another app's root handler", passed);
                        network.ForeignRoot = false;
                        network.ForeignPage = true; rejected = false;
                        try { await controller.SetTailscaleAsync(true); } catch (NetworkSetupException) { rejected = true; }
                        Check(rejected && network.ForeignPage && !network.PageOwned && !SettingsStore.Load().UseTailscale, "phone page refuses to replace an unrelated Serve handler", passed);
                        network.ForeignPage = false;
                        using (var response = await client.GetAsync(Paths.Api + "/")) Check(response.IsSuccessStatusCode && Controller.MatchingProcesses(Paths.ProxyExe).Select(process => { int id = process.Id; process.Dispose(); return id; }).Single() == proxyId, "network toggles keep the same local proxy process and API running", passed);
                        Check(!network.Commands.Any(value => value.Contains("reset") || value.StartsWith("down", StringComparison.Ordinal)), "network toggles never reset Serve or disconnect the shared tailnet", passed);
                    }
                    options = SettingsStore.Current;
                    await controller.StopAsync();
                    Check(!Controller.MatchingProcesses(Paths.ProxyExe).Any(), "owned proxy stops cleanly", passed);
                    string config = Path.Combine(options.ProxyDirectory, "config.yaml");
                    File.WriteAllText(config, ConfigEditor.Set(File.ReadAllText(config), new[] { "plugins", "enabled" }, "false") + "\n# keep-custom-marker\n");
                    string before = File.ReadAllText(config);
                    int oldPort = options.Port;
                    do
                    {
                        listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
                        options.Port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
                    } while (options.Port == oldPort);
                    await Provisioner.InstallAsync(options, s => { }, CancellationToken.None);
                    Check(File.ReadAllText(config).Contains("# keep-custom-marker") && Directory.GetFiles(options.ProxyDirectory, "config.yaml.proxydeck-*.bak").Length > 0, "reinstall preserves existing configuration and creates a backup", passed);
                    Check(ConfigEditor.Read(File.ReadAllText(config), "server", "port") == options.Port.ToString(), "existing v8 configuration uses the newly selected API port", passed);
                    Check(Directory.GetFiles(options.ProxyDirectory, "config.yaml.proxydeck-*.bak").Any(file => File.ReadAllText(file) == before), "port change preserves the exact previous configuration in a backup", passed);
                    SettingsStore.Save(options); controller.ResetConfiguration();
                    await controller.StartAsync(); Check(controller.View.Ready, "repaired installation restarts on the newly selected API port", passed); await controller.StopAsync();
                }
            }
            catch (Exception failure) { error = failure.GetType().Name + ": " + Controller.Friendly(failure); }
            if (controller != null) { await controller.StopAsync(); controller.Dispose(); }
            SettingsStore.DataRoot = originalRoot; SettingsStore.Current = original;
            File.WriteAllText(output, new JavaScriptSerializer().Serialize(new { ok = error.Length == 0, integration = integration, passed = passed, error = error, testDirectory = testRoot }));
            return error.Length == 0 ? 0 : 1;
        }
    }
}
