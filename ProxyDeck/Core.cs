using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using TimeoutException = System.TimeoutException;

namespace ProxyDeck
{
    internal static class Paths
    {
        internal static readonly string Root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        internal static string Proxy { get { return SettingsStore.Current.ProxyDirectory; } }
        internal static string ProxyExe { get { return Path.Combine(Proxy, "cli-proxy-api.exe"); } }
        internal static readonly string Tailscale = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
        internal static string Api { get { return "http://127.0.0.1:" + SettingsStore.Current.Port; } }
        internal const string Fleet = "/v0/management/plugins/codex-fleet-manager";
        internal static void Log(string message)
        {
            try
            {
                lock (typeof(Paths))
                {
                    Directory.CreateDirectory(SettingsStore.DataRoot);
                    string file = Path.Combine(SettingsStore.DataRoot, "proxy-deck.log");
                    if (File.Exists(file) && new FileInfo(file).Length > 131072)
                        File.WriteAllLines(file, File.ReadAllLines(file).Reverse().Take(120).Reverse());
                    File.AppendAllText(file, DateTimeOffset.Now.ToString("o") + " " + message + Environment.NewLine);
                }
            }
            catch { }
        }
    }

    internal static class Json
    {
        internal static Dictionary<string, object> Parse(string text) { return new JavaScriptSerializer().DeserializeObject(text) as Dictionary<string, object> ?? new Dictionary<string, object>(); }
        internal static Dictionary<string, object> Map(object value) { return value as Dictionary<string, object> ?? new Dictionary<string, object>(); }
        internal static object Get(Dictionary<string, object> map, string key) { object value; return map.TryGetValue(key, out value) ? value : null; }
        internal static string Str(Dictionary<string, object> map, string key) { return Convert.ToString(Get(map, key), CultureInfo.InvariantCulture) ?? ""; }
        internal static bool Bool(Dictionary<string, object> map, string key) { return Get(map, key) is bool && (bool)Get(map, key); }
        internal static IEnumerable<object> Items(object value) { var list = value as IEnumerable; return list == null || value is string ? Enumerable.Empty<object>() : list.Cast<object>(); }
    }

    internal sealed class Quota
    {
        internal bool Known;
        internal double Remaining;
        internal DateTimeOffset? Reset;
        internal string Kind;
        internal static Quota Parse(object value)
        {
            var d = Json.Map(value);
            var q = new Quota { Kind = Json.Str(d, "kind") };
            double percent;
            q.Known = !Json.Bool(d, "missing") && Json.Get(d, "remaining_percent") != null &&
                Double.TryParse(Json.Str(d, "remaining_percent"), NumberStyles.Float, CultureInfo.InvariantCulture, out percent);
            if (q.Known) q.Remaining = Math.Max(0, Math.Min(100, Convert.ToDouble(Json.Get(d, "remaining_percent"), CultureInfo.InvariantCulture)));
            DateTimeOffset reset;
            if (DateTimeOffset.TryParse(Json.Str(d, "reset_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out reset)) q.Reset = reset;
            return q;
        }
    }

    internal sealed class Account
    {
        internal string Id, Name, Email;
        internal bool Available;
        internal double CacheAge;
        internal bool SupportsManualResets;
        internal int? ManualResets;
        internal int? FableManualResets;
        internal Quota FableWeekly;
        internal Quota Short, Long;
        internal Account Copy() { return (Account)MemberwiseClone(); }
        internal static int? ParseManualResets(Dictionary<string, object> data)
        {
            int count;
            return Int32.TryParse(Json.Str(data, "reset_credits_available_count"), NumberStyles.Integer, CultureInfo.InvariantCulture, out count) && count >= 0
                ? count : (int?)null;
        }
    }

    internal sealed class Snapshot
    {
        internal bool Desired, Busy, ProxyReady, NetworkReady, Warmup;
        internal string Stage = "Ready to start", Error = "", RemoteUrl = "";
        internal DateTimeOffset? ReadAt;
        internal List<Account> Accounts = new List<Account>();
        internal bool Ready { get { return Desired && ProxyReady && (!SettingsStore.Current.UseTailscale || NetworkReady) && !Busy && Error.Length == 0; } }
    }

    internal sealed class AuthException : Exception
    {
        internal AuthException() : base("Management key rejected. Automatic retries have been paused.") { }
    }
    internal sealed class NetworkSetupException : InvalidOperationException
    {
        internal NetworkSetupException(string message) : base(message) { }
    }

    internal sealed class Controller : IDisposable
    {
        internal Snapshot View = new Snapshot();
        internal event Action Changed;
        readonly HttpClient http;
        readonly ClaudeWarmup claudeWarmup;
        readonly PhoneDashboard phoneDashboard = new PhoneDashboard();
        readonly SemaphoreSlim lifecycle = new SemaphoreSlim(1, 1);
        readonly SemaphoreSlim refresh = new SemaphoreSlim(1, 1);
        readonly Dictionary<string, string> names = new Dictionary<string, string>();
        readonly Func<string, string, int, Task<string>> command;
        readonly Func<bool, Task> networkService;
        Process proxyProcess;
        bool proxyStartedHere;
        bool authBlocked;
        int lastRosterCount;
        DateTimeOffset lastNetworkCheck = DateTimeOffset.MinValue, lastQuotaRefresh = DateTimeOffset.MinValue;
        internal Controller(Func<string, string, int, Task<string>> execute = null, Func<bool, Task> service = null, HttpMessageHandler handler = null)
        {
            command = execute ?? Run; networkService = service ?? SetNetworkService;
            http = new HttpClient(handler ?? new HttpClientHandler { UseProxy = false });
            http.Timeout = TimeSpan.FromSeconds(6);
            claudeWarmup = new ClaudeWarmup(Path.Combine(SettingsStore.DataRoot, "claude-warmup-state.json"), ClaudeRequest);
        }

        async Task<Dictionary<string, object>> ClaudeRequest(string path, HttpMethod method, object body, bool access)
        {
            if (access && method == HttpMethod.Post && (!View.Desired || !SettingsStore.Current.AutoWarm || !SettingsStore.Current.ClaudeAutoWarm))
                throw new InvalidOperationException("Claude warmup was canceled.");
            using (var client = new HttpClient(new HttpClientHandler { UseProxy = false }))
            using (var request = new HttpRequestMessage(method, Paths.Api + path))
            {
                client.Timeout = TimeSpan.FromSeconds(90);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access ? AccessKey() : ManagementKey());
                if (path == "/v1/messages") request.Headers.Add("anthropic-version", "2023-06-01");
                if (body != null) request.Content = new StringContent(new JavaScriptSerializer().Serialize(body), System.Text.Encoding.UTF8, "application/json");
                using (var response = await client.SendAsync(request))
                {
                    if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Claude request failed (" + (int)response.StatusCode + ").");
                    return Json.Parse(await response.Content.ReadAsStringAsync());
                }
            }
        }

        void Signal() { var callback = Changed; if (callback != null) callback(); }
        void Stage(string value) { View.Stage = value; Signal(); }

        internal static async Task<string> Run(string exe, string args, int timeout)
        {
            return await Task.Run(() =>
            {
                using (var p = new Process())
                {
                    p.StartInfo = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
                    p.Start();
                    var output = p.StandardOutput.ReadToEndAsync();
                    var error = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(timeout)) { try { p.Kill(); } catch { } throw new TimeoutException("The operation timed out."); }
                    Task.WaitAll(output, error);
                    if (p.ExitCode != 0) throw new InvalidOperationException("The operation failed (" + p.ExitCode + ").");
                    return output.Result;
                }
            });
        }

        internal string ManagementKey()
        {
            if (SettingsStore.Current.ProtectedManagementKey.Length > 0) return SettingsStore.Unprotect(SettingsStore.Current.ProtectedManagementKey);
            var data = Json.Parse(File.ReadAllText(Path.Combine(Paths.Proxy, "local-credentials.json")));
            string key = Json.Str(data, "managementKey");
            if (String.IsNullOrWhiteSpace(key)) throw new AuthException();
            return key;
        }

        internal string AccessKey()
        {
            if (SettingsStore.Current.ProtectedAccessKey.Length > 0) return SettingsStore.Unprotect(SettingsStore.Current.ProtectedAccessKey);
            string file = Path.Combine(Paths.Proxy, "local-credentials.json");
            if (File.Exists(file)) { string key = Json.Str(Json.Parse(File.ReadAllText(file)), "accessKey"); if (key.Length > 0) return key; }
            throw new InvalidOperationException("Get your existing client API key from the CLIProxy management panel.");
        }

        async Task<Dictionary<string, object>> Api(string path, bool post)
        { return await Api(path, post ? HttpMethod.Post : HttpMethod.Get, post ? (object)new { } : null); }

        async Task<Dictionary<string, object>> Api(string path, HttpMethod method, object body)
        {
            if (authBlocked) throw new AuthException();
            using (var request = new HttpRequestMessage(method, Paths.Api + path))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ManagementKey());
                if (body != null) request.Content = new StringContent(new JavaScriptSerializer().Serialize(body), System.Text.Encoding.UTF8, "application/json");
                using (var response = await http.SendAsync(request))
                {
                    if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        authBlocked = true;
                        throw new AuthException();
                    }
                    if (response.StatusCode == HttpStatusCode.NotFound) throw new InvalidOperationException("Fleet Manager or the management API is unavailable. Open Setup & components to repair it.");
                    response.EnsureSuccessStatusCode();
                    return Json.Parse(await response.Content.ReadAsStringAsync());
                }
            }
        }

        internal static string MaskEmail(string email)
        {
            int at = email.IndexOf('@');
            if (at < 0) return "Codex account";
            return email.Substring(0, Math.Min(4, at)) + "…" + email.Substring(at);
        }

        internal static List<Account> ParseAccounts(Dictionary<string, object> root, Dictionary<string, string> labels)
        {
            var result = new List<Account>();
            foreach (var item in Json.Items(Json.Get(root, "accounts")))
            {
                var data = Json.Map(item);
                string id = Json.Str(data, "auth_id"), email;
                if (!labels.TryGetValue(id, out email)) email = "";
                double age;
                Double.TryParse(Json.Str(data, "cache_age_seconds"), NumberStyles.Float, CultureInfo.InvariantCulture, out age);
                result.Add(new Account { Id = id, Name = "Account " + (result.Count + 1).ToString("00"), Email = MaskEmail(email),
                    Available = Json.Bool(data, "available"), Short = Quota.Parse(Json.Get(data, "five_hour")), Long = Quota.Parse(Json.Get(data, "long_window")), CacheAge = Math.Max(0, age),
                    SupportsManualResets = true, ManualResets = Account.ParseManualResets(data) });
            }
            return result;
        }

        async Task ReadNetwork(bool ensureServe, bool enabling = false)
        {
            if (!SettingsStore.Current.UseTailscale && !enabling) { View.NetworkReady = false; View.RemoteUrl = ""; return; }
            View.NetworkReady = false;
            lastNetworkCheck = DateTimeOffset.UtcNow;
            var status = Json.Parse(await command(Paths.Tailscale, "status --json", 8000));
            string state = Json.Str(status, "BackendState");
            if (ensureServe && state == "Stopped")
            {
                await command(Paths.Tailscale, "up --timeout=15s", 20000);
                status = Json.Parse(await command(Paths.Tailscale, "status --json", 8000));
                state = Json.Str(status, "BackendState");
            }
            View.NetworkReady = state == "Running";
            if (state == "NeedsLogin")
            {
                throw new NetworkSetupException("Open Setup & components to sign in to Tailscale.");
            }
            if (state == "NeedsMachineAuth") throw new NetworkSetupException("Approve this computer in the Tailscale admin console.");
            if (!View.NetworkReady) throw new InvalidOperationException("Tailscale is disconnected. Check your Tailscale account.");
            string dns = Json.Str(Json.Map(Json.Get(status, "Self")), "DNSName").TrimEnd('.');
            string endpoint = dns + ":" + SettingsStore.Current.Port;
            if (dns.Length > 0) View.RemoteUrl = "https://" + endpoint + PhoneDashboard.Path;
            if (dns.Length == 0) { View.NetworkReady = false; throw new NetworkSetupException("Complete the Tailscale MagicDNS and HTTPS setup."); }
            try
            {
                var serve = Json.Parse(await command(Paths.Tailscale, "serve status --json", 8000));
                var web = Json.Map(Json.Get(serve, "Web"));
                var node = Json.Map(Json.Get(web, endpoint));
                var handler = Json.Map(Json.Get(Json.Map(Json.Get(node, "Handlers")), "/"));
                if (Json.Str(handler, "Proxy") != Paths.Api)
                {
                    View.NetworkReady = false;
                    if (handler.Count > 0) throw new NetworkSetupException("This Tailscale port serves another app. Choose a different port in Setup & components.");
                    if (ensureServe)
                    {
                        await command(Paths.Tailscale, "serve --bg --yes --https=" + SettingsStore.Current.Port + " " + Paths.Api, 15000);
                        // Confirm the persistent handler, including after first-time Serve consent.
                        var verified = Json.Parse(await command(Paths.Tailscale, "serve status --json", 8000));
                        var configured = Json.Map(Json.Get(Json.Map(Json.Get(verified, "Web")), endpoint));
                        View.NetworkReady = Json.Str(Json.Map(Json.Get(Json.Map(Json.Get(configured, "Handlers")), "/")), "Proxy") == Paths.Api;
                    }
                    if (!View.NetworkReady) throw new NetworkSetupException("Enable Tailscale HTTPS/Serve, then check the connection again.");
                }
                if (ensureServe) phoneDashboard.EnsureStarted();
                var current = Json.Parse(await command(Paths.Tailscale, "serve status --json", 8000));
                var page = ServeHandler(current, PhoneDashboard.Path);
                if (PhoneDashboard.Target.Length == 0 || Json.Str(page, "Proxy") != PhoneDashboard.Target)
                {
                    View.NetworkReady = false;
                    if (page.Count > 0 && Json.Str(page, "Proxy") != phoneDashboard.PreviousTarget)
                        throw new NetworkSetupException("The phone dashboard path serves another app. Remove that path or choose a different port in Setup & components.");
                    if (ensureServe)
                    {
                        await command(Paths.Tailscale, "serve --bg --yes --https=" + SettingsStore.Current.Port + " --set-path=" + PhoneDashboard.Path + " " + PhoneDashboard.Target, 15000);
                        current = Json.Parse(await command(Paths.Tailscale, "serve status --json", 8000));
                        View.NetworkReady = Json.Str(ServeHandler(current, PhoneDashboard.Path), "Proxy") == PhoneDashboard.Target;
                    }
                    if (!View.NetworkReady) throw new NetworkSetupException("The phone quota page is unavailable. Turn Tailscale off and on in Proxy Deck to repair it.");
                }
            }
            catch (Exception error) { View.NetworkReady = false; if (error is NetworkSetupException) throw; throw new NetworkSetupException("Enable Tailscale HTTPS/Serve, then check the connection again."); }
            lastNetworkCheck = DateTimeOffset.UtcNow;
        }

        internal static Task SetNetworkService(bool running)
        {
            return Task.Run(() =>
            {
                if (!running)
                {
                    string vendorUi = Path.Combine(Path.GetDirectoryName(Paths.Tailscale), "tailscale-ipn.exe");
                    foreach (var process in MatchingProcesses(vendorUi))
                        try { process.Kill(); process.WaitForExit(2000); } finally { process.Dispose(); }
                }
                using (var service = new ServiceController("Tailscale"))
                {
                    if (service.Status == ServiceControllerStatus.StopPending) service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
                    service.Refresh();
                    if (running)
                    {
                        if (service.Status == ServiceControllerStatus.Stopped) service.Start();
                        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
                    }
                    else if (service.Status != ServiceControllerStatus.Stopped)
                    {
                        service.Stop(); service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
                    }
                }
            });
        }

        async Task EnsureNetworkAsync(bool enabling = false)
        {
            await networkService(true);
            Exception failure = null;
            for (int i = 0; i < 8; i++)
            {
                try { await ReadNetwork(true, enabling); return; }
                catch (Exception error) { if (error is NetworkSetupException) throw; failure = error; }
                if (i < 7) await Task.Delay(1000);
            }
            throw failure;
        }

        internal bool TailscaleConfigured
        {
            get
            {
                if (!File.Exists(Paths.Tailscale)) return false;
                try
                {
                    string value = ConfigEditor.Read(File.ReadAllText(Path.Combine(Paths.Proxy, "config.yaml")), "management", "allow-remote");
                    return value.Split('#')[0].Trim() == "true";
                }
                catch { return false; }
            }
        }

        internal async Task SetWarmupAsync(bool enabled)
        {
            if (!await lifecycle.WaitAsync(0)) return;
            View.Busy = true; Stage("Updating Auto Warm");
            await refresh.WaitAsync();
            try
            {
                if (!View.Desired || !View.ProxyReady) throw new InvalidOperationException("Start CLIProxy before changing Auto Warm.");
                var settings = await Api(Paths.Fleet + "/settings", false);
                settings["enable_reset_probe"] = enabled;
                await Api(Paths.Fleet + "/settings", HttpMethod.Put, settings);
                var confirmed = await Api(Paths.Fleet + "/settings", false);
                View.Warmup = Json.Bool(confirmed, "enable_reset_probe");
                if (View.Warmup != enabled) throw new InvalidOperationException("Auto Warm did not change. Refresh and try again.");
                var options = SettingsStore.Current.Copy(); options.AutoWarm = enabled; SettingsStore.Save(options);
            }
            finally { refresh.Release(); View.Busy = false; lifecycle.Release(); Signal(); }
        }

        internal async Task SetTailscaleAsync(bool enabled)
        {
            if (!await lifecycle.WaitAsync(0)) return;
            View.Busy = true; Stage(enabled ? "Enabling Tailscale" : "Disabling Tailscale");
            await refresh.WaitAsync();
            try
            {
                if (!View.Desired || !View.ProxyReady) throw new InvalidOperationException("Start CLIProxy before changing Tailscale access.");
                if (enabled)
                {
                    await EnsureNetworkAsync(true);
                }
                else
                {
                    var serve = Json.Parse(await command(Paths.Tailscale, "serve status --json", 8000));
                    if (PhoneDashboard.Target.Length > 0 && Json.Str(ServeHandler(serve, PhoneDashboard.Path), "Proxy") == PhoneDashboard.Target)
                    {
                        await command(Paths.Tailscale, "serve --bg --yes --https=" + SettingsStore.Current.Port + " --set-path=" + PhoneDashboard.Path + " off", 15000);
                        if (Json.Str(ServeHandler(Json.Parse(await command(Paths.Tailscale, "serve status --json", 8000)), PhoneDashboard.Path), "Proxy") == PhoneDashboard.Target)
                            throw new InvalidOperationException("The phone quota page is still enabled. Try again.");
                    }
                    if (OwnsServeHandler(serve))
                    {
                        await command(Paths.Tailscale, "serve --bg --yes --https=" + SettingsStore.Current.Port + " --set-path=/ off", 15000);
                        if (OwnsServeHandler(Json.Parse(await command(Paths.Tailscale, "serve status --json", 8000))))
                            throw new InvalidOperationException("Tailscale access is still enabled. Try again.");
                    }
                    if (SettingsStore.Current.ExclusiveTailscale) await networkService(false);
                    phoneDashboard.Dispose();
                    View.NetworkReady = false; View.RemoteUrl = "";
                }
                var options = SettingsStore.Current.Copy(); options.UseTailscale = enabled; SettingsStore.Save(options);
                View.Error = "";
            }
            finally { refresh.Release(); View.Busy = false; lifecycle.Release(); Signal(); }
        }

        static bool OwnsServeHandler(Dictionary<string, object> serve)
        {
            return Json.Map(Json.Get(serve, "Web")).Any(entry => entry.Key.EndsWith(":" + SettingsStore.Current.Port, StringComparison.Ordinal) &&
                Json.Str(Json.Map(Json.Get(Json.Map(Json.Get(Json.Map(entry.Value), "Handlers")), "/")), "Proxy") == Paths.Api);
        }
        static Dictionary<string, object> ServeHandler(Dictionary<string, object> serve, string path)
        {
            return Json.Map(Json.Get(serve, "Web")).Where(entry => entry.Key.EndsWith(":" + SettingsStore.Current.Port, StringComparison.Ordinal))
                .Select(entry => Json.Map(Json.Get(Json.Map(Json.Get(Json.Map(entry.Value), "Handlers")), path))).FirstOrDefault() ?? new Dictionary<string, object>();
        }

        internal async Task StartAsync()
        {
            if (!await lifecycle.WaitAsync(0)) return;
            View.Desired = true; View.Busy = true; View.Error = ""; Signal();
            try
            {
                Exception networkError = null;
                if (SettingsStore.Current.UseTailscale)
                {
                try
                {
                Stage("Preparing Tailscale");
                // Persisted login and Serve configuration survive service stops.
                await EnsureNetworkAsync();
                }
                catch (Exception error) { networkError = error; }
                }
                Stage("Starting CLIProxy");
                await EnsureProxy();
                if (SettingsStore.Current.ApplyFleetSettings) await ApplyFleetSettingsAsync();
                Stage("Preparing account services");
                // The HTTP listener can be ready before Fleet Manager's initial
                // roster/quota refresh. Wait for that data instead of a fixed delay.
                for (int i = 0; i < 12; i++)
                {
                    await RefreshAsync(false, false, true, false);
                    if (lastRosterCount > 0 || View.Error.Length > 0) break;
                    await Task.Delay(1000);
                }
                if (networkError != null) throw networkError;
                Stage("SYSTEM READY");
            }
            catch (Exception error)
            {
                View.Error = Friendly(error); Stage(View.ProxyReady ? "Local proxy ready · check the network" : "Startup failed");
                Paths.Log("start failed: " + error.GetType().Name);
            }
            finally { View.Busy = false; lifecycle.Release(); Signal(); }
        }

        async Task EnsureProxy()
        {
            if (!File.Exists(Paths.ProxyExe)) throw new FileNotFoundException("CLIProxy installation not found.");
            var existing = MatchingProcesses(Paths.ProxyExe).ToArray();
            if (existing.Length > 1) throw new InvalidOperationException("Multiple CLIProxy processes are running. Close the other launcher.");
            if (existing.Length == 1) proxyProcess = existing[0];
            else
            {
                EnsureApiPortAvailable(SettingsStore.Current.Port);
                proxyStartedHere = true; proxyProcess = new Process();
                proxyProcess.StartInfo = new ProcessStartInfo(Paths.ProxyExe, "-config \"" + Path.Combine(Paths.Proxy, "config.yaml") + "\"")
                { WorkingDirectory = Paths.Proxy, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
                // Drain output without copying upstream content or credentials into app logs.
                proxyProcess.OutputDataReceived += (s, e) => { };
                proxyProcess.ErrorDataReceived += (s, e) => { };
                proxyProcess.Start(); proxyProcess.BeginOutputReadLine(); proxyProcess.BeginErrorReadLine();
                Paths.Log("proxy started");
            }
            for (int i = 0; i < 20; i++)
            {
                try
                {
                    using (var response = await http.GetAsync(Paths.Api + "/"))
                        if (response.IsSuccessStatusCode) { View.ProxyReady = true; return; }
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) { }
                if (proxyProcess.HasExited) throw new InvalidOperationException("CLIProxy could not start. Check the configured API port.");
                await Task.Delay(500);
            }
            throw new TimeoutException("CLIProxy did not respond.");
        }

        internal static void EnsureApiPortAvailable(int port)
        {
            // Tailscale Serve may already listen on this port at the tailnet IP.
            // Test the actual local API endpoint instead of every network adapter.
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
            try { probe.ExclusiveAddressUse = true; probe.Start(1); }
            catch (System.Net.Sockets.SocketException error)
            {
                throw new InvalidOperationException(error.SocketErrorCode == System.Net.Sockets.SocketError.AddressAlreadyInUse
                    ? "The API port " + port + " is already in use on 127.0.0.1. Close the other local server or choose another API port."
                    : "The API port " + port + " is unavailable on 127.0.0.1. Check Windows port reservations or choose another API port.");
            }
            finally { probe.Stop(); }
        }

        internal static IEnumerable<Process> MatchingProcesses(string path)
        {
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
            {
                bool matches = false;
                try { matches = String.Equals(p.MainModule.FileName, path, StringComparison.OrdinalIgnoreCase); } catch { }
                if (matches) yield return p; else p.Dispose();
            }
        }

        internal async Task RefreshAsync(bool requestFresh, bool checkNetwork, bool updateRouting = true, bool publishQuotas = true)
        {
            if (!await refresh.WaitAsync(0)) return;
            try
            {
                if (requestFresh && DateTimeOffset.UtcNow - lastQuotaRefresh > TimeSpan.FromMinutes(1))
                {
                    await Api(Paths.Fleet + "/refresh", true);
                    lastQuotaRefresh = DateTimeOffset.UtcNow;
                    await Task.Delay(1800);
                }
                if (names.Count == 0 || requestFresh)
                {
                    var roster = await Api("/v0/management/auth-files", false);
                    foreach (var item in Json.Items(Json.Get(roster, "files")))
                    {
                        var account = Json.Map(item);
                        string name = Json.Str(account, "name");
                        if (name.Length > 0) names[name] = Json.Str(account, "email");
                    }
                }
                var root = await Api(Paths.Fleet + "/status?format=json", false);
                if (updateRouting && (SettingsStore.Current.PreferWeeklyQuota || SettingsStore.Current.ManualPriority) && await UpdateWeeklyRoutingAsync(root))
                    root = await Api(Paths.Fleet + "/status?format=json", false);
                var accounts = ParseAccounts(root, names);
                RememberPriorityAccounts(accounts);
                lastRosterCount = accounts.Count;
                View.Warmup = Json.Bool(Json.Map(Json.Get(root, "settings")), "enable_reset_probe");
                if (SettingsStore.Current.ClaudeAutoWarm)
                    await claudeWarmup.Tick(updateRouting && View.Warmup && SettingsStore.Current.AutoWarm, SettingsStore.Current.ResetDelaySeconds, DateTimeOffset.UtcNow, requestFresh);
                if (SettingsStore.Current.ClaudeAutoWarm && claudeWarmup.Account != null)
                    accounts.Add(claudeWarmup.Account.Copy());
                // Background maintenance must not replace the user's last explicit snapshot.
                if (publishQuotas) { View.Accounts = accounts; View.ReadAt = DateTimeOffset.Now; }
                View.ProxyReady = true;
                if (!View.Busy && (!SettingsStore.Current.UseTailscale || View.NetworkReady)) View.Error = "";
                if (checkNetwork && DateTimeOffset.UtcNow - lastNetworkCheck > TimeSpan.FromMinutes(2)) await ReadNetwork(false);
            }
            catch (Exception error)
            {
                View.Error = Friendly(error);
                if (!(error is AuthException))
                {
                    var proxy = MatchingProcesses(Paths.ProxyExe).ToArray();
                    View.ProxyReady = proxy.Length > 0;
                    foreach (var process in proxy) process.Dispose();
                }
                Paths.Log("quota read failed: " + error.GetType().Name);
            }
            finally { refresh.Release(); Signal(); }
        }

        internal void AllowAuthRetry() { authBlocked = false; }
        internal void ResetConfiguration()
        {
            phoneDashboard.Dispose();
            authBlocked = false; names.Clear(); View.Accounts.Clear(); View.ReadAt = null;
            View.RemoteUrl = ""; View.NetworkReady = false; View.ProxyReady = false;
            lastQuotaRefresh = lastNetworkCheck = DateTimeOffset.MinValue;
        }

        internal async Task ApplyFleetSettingsAsync()
        {
            var settings = await Api(Paths.Fleet + "/settings", false);
            // GET returns a settings payload. Keep every unrelated field intact.
            // RefreshAsync applies quota priorities before enabling the scheduler.
            settings["handle_enabled"] = false;
            settings["retry_enabled"] = false;
            settings["enable_reset_probe"] = SettingsStore.Current.AutoWarm;
            settings["probe_on_provisional_roster"] = false;
            settings["refresh_on_startup"] = true;
            settings["refresh_after_reset_delay"] = SettingsStore.Current.ResetDelaySeconds + "s";
            await Api(Paths.Fleet + "/settings", HttpMethod.Put, settings);
            SettingsStore.Current.ApplyFleetSettings = false; SettingsStore.Save(SettingsStore.Current);
        }

        internal static int WeeklyPriority(Dictionary<string, object> account, DateTimeOffset now)
        {
            var window = Json.Map(Json.Get(account, "long_window"));
            double remaining;
            DateTimeOffset reset;
            if (Json.Str(window, "kind") != "weekly" || Json.Bool(window, "missing") ||
                !Double.TryParse(Json.Str(window, "remaining_percent"), NumberStyles.Float, CultureInfo.InvariantCulture, out remaining) ||
                Double.IsNaN(remaining) || Double.IsInfinity(remaining) || remaining < 0 || remaining > 100 ||
                !DateTimeOffset.TryParse(Json.Str(window, "reset_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out reset) || reset <= now)
                return 0;
            // Fleet still rejects exhausted, blocked and otherwise unusable accounts.
            // Plugin priorities do not change CPA tiers, so Auto Warm retains the full roster.
            return 1 + (int)Math.Floor(remaining * 1000);
        }

        internal const int WeeklySwitchMargin = 10000; // Ten percentage points at 1,000 units per point.
        internal const int ActiveWeeklyPriority = 200001;

        internal static string SelectWeeklyAccount(Dictionary<string, object> root, string preferred, DateTimeOffset now)
        {
            var ready = Json.Items(Json.Get(root, "accounts")).Select(Json.Map)
                .Where(a => Json.Bool(a, "available") && !Json.Bool(a, "auth_failure") && WeeklyPriority(a, now) > 1 &&
                    Json.Str(a, "auth_id").Length > 0 &&
                    !Json.Bool(Json.Map(Json.Get(a, "five_hour")), "exhausted") &&
                    (!Quota.Parse(Json.Get(a, "five_hour")).Known || Quota.Parse(Json.Get(a, "five_hour")).Remaining > 0))
                .OrderByDescending(a => WeeklyPriority(a, now)).ThenBy(a => Json.Str(a, "auth_id"), StringComparer.Ordinal).ToList();
            if (ready.Count == 0) return "";
            // Seed from Fleet on first use; subsequent launches retain our confirmed preference.
            if (String.IsNullOrEmpty(preferred)) preferred = Json.Str(root, "last_selected");
            if (String.IsNullOrEmpty(preferred)) preferred = Json.Str(root, "next_auth_id");
            var current = ready.FirstOrDefault(a => Json.Str(a, "auth_id") == preferred);
            if (current != null && WeeklyPriority(ready[0], now) - WeeklyPriority(current, now) <= WeeklySwitchMargin)
                return preferred;
            return Json.Str(ready[0], "auth_id");
        }

        internal static List<Dictionary<string, object>> OrderedPriorityAccounts(Dictionary<string, object> root, IEnumerable<string> order)
        {
            var positions = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string id in order ?? Enumerable.Empty<string>())
                if (!String.IsNullOrWhiteSpace(id) && !positions.ContainsKey(id)) positions.Add(id, positions.Count);
            return Json.Items(Json.Get(root, "accounts")).Select(Json.Map).Where(account => Json.Str(account, "auth_id").Length > 0)
                .OrderBy(account => positions.ContainsKey(Json.Str(account, "auth_id")) ? positions[Json.Str(account, "auth_id")] : Int32.MaxValue)
                .ThenBy(account => Json.Str(account, "auth_id"), StringComparer.Ordinal).ToList();
        }

        internal static bool ManualAccountUsable(Dictionary<string, object> account)
        {
            var shortQuota = Quota.Parse(Json.Get(account, "five_hour"));
            var longQuota = Quota.Parse(Json.Get(account, "long_window"));
            return Json.Bool(account, "available") && !Json.Bool(account, "auth_failure") && !Json.Bool(account, "disabled") &&
                !Json.Bool(Json.Map(Json.Get(account, "five_hour")), "exhausted") &&
                !Json.Bool(Json.Map(Json.Get(account, "long_window")), "exhausted") &&
                (!shortQuota.Known || shortQuota.Remaining > 0) && (!longQuota.Known || longQuota.Remaining > 0);
        }

        async Task<bool> UpdateWeeklyRoutingAsync(Dictionary<string, object> root, AppSettings options = null, bool persist = true)
        {
            options = options ?? SettingsStore.Current;
            bool changed = false;
            var now = DateTimeOffset.UtcNow;
            var ordered = OrderedPriorityAccounts(root, options.AccountOrder);
            string selected = options.ManualPriority ? "" : SelectWeeklyAccount(root, options.WeeklyPreferredAccount, now);
            // Promote the replacement before demoting the old account. Fleet still
            // handles immediate exhaustion/failure between our status polls.
            foreach (var account in Json.Items(Json.Get(root, "accounts")).Select(Json.Map)
                .OrderByDescending(a => Json.Str(a, "auth_id") == selected))
            {
                string id = Json.Str(account, "auth_id");
                if (id.Length == 0) continue;
                int priority = options.ManualPriority ? ManualAccountUsable(account) ? 300000 + ordered.Count - ordered.FindIndex(candidate => Json.Str(candidate, "auth_id") == id) : 0
                    : id == selected ? ActiveWeeklyPriority : WeeklyPriority(account, now), current;
                if (Int32.TryParse(Json.Str(account, "scheduler_priority"), out current) && current == priority) continue;
                await Api(Paths.Fleet + "/annotations/account", new HttpMethod("PATCH"), new { auth_id = id, scheduler_priority = priority });
                changed = true;
            }
            var settings = Json.Map(Json.Get(root, "settings"));
            if (!Json.Bool(settings, "handle_enabled") || !Json.Bool(settings, "enable_usage_feedback"))
            {
                settings = await Api(Paths.Fleet + "/settings", false);
                settings["handle_enabled"] = true;
                settings["enable_usage_feedback"] = true;
                await Api(Paths.Fleet + "/settings", HttpMethod.Put, settings);
                changed = true;
            }
            // Persist only after all writes succeed, so a failed update cannot
            // replace the remembered active account with an unconfirmed choice.
            if (!options.ManualPriority && options.WeeklyPreferredAccount != selected)
            {
                if (persist)
                {
                    var updated = options.Copy(); updated.WeeklyPreferredAccount = selected; SettingsStore.Save(updated);
                }
                else options.WeeklyPreferredAccount = selected;
            }
            return changed;
        }

        void RememberPriorityAccounts(IEnumerable<Account> accounts)
        {
            // Store identities separately from the user's quota snapshot; never cache tokens or quota data here.
            try
            {
                var text = new JavaScriptSerializer().Serialize(new { proxy = Paths.Proxy, accounts = accounts.Select(account =>
                    new { id = account.Id, name = account.Name, email = account.Email }).ToArray() });
                string path = Path.Combine(SettingsStore.DataRoot, "priority-accounts.json");
                if (File.Exists(path) && File.ReadAllText(path) == text) return;
                Directory.CreateDirectory(SettingsStore.DataRoot);
                SettingsStore.AtomicWrite(path, text);
            }
            catch { Paths.Log("Could not retain account names for offline priority editing."); }
        }

        List<Account> ReadRememberedPriorityAccounts()
        {
            var accounts = new List<Account>();
            try
            {
                string path = Path.Combine(SettingsStore.DataRoot, "priority-accounts.json");
                if (File.Exists(path))
                {
                    var root = Json.Parse(File.ReadAllText(path));
                    if (String.Equals(Json.Str(root, "proxy"), Paths.Proxy, StringComparison.OrdinalIgnoreCase))
                        accounts.AddRange(Json.Items(Json.Get(root, "accounts")).Select(Json.Map)
                            .Where(item => !String.IsNullOrWhiteSpace(Json.Str(item, "id")))
                            .Select(item => new Account { Id = Json.Str(item, "id"), Name = Json.Str(item, "name"), Email = Json.Str(item, "email") }));
                }
            }
            catch { Paths.Log("Could not read saved priority account names."); }
            foreach (string id in SettingsStore.Current.AccountOrder)
                if (!accounts.Any(account => account.Id == id)) accounts.Add(new Account { Id = id, Name = id, Email = "Saved account" });
            return accounts;
        }

        internal async Task<List<Account>> ReadPriorityAccountsAsync()
        {
            await refresh.WaitAsync();
            try
            {
                if (!View.ProxyReady)
                    return ReadRememberedPriorityAccounts();
                var roster = await Api("/v0/management/auth-files", false);
                var labels = new Dictionary<string, string>();
                foreach (var item in Json.Items(Json.Get(roster, "files")).Select(Json.Map))
                    if (Json.Str(item, "provider") == "codex") labels[Json.Str(item, "name")] = Json.Str(item, "email");
                var root = await Api(Paths.Fleet + "/status?format=json", false);
                var accounts = ParseAccounts(root, labels);
                foreach (var account in accounts)
                {
                    var data = Json.Items(Json.Get(root, "accounts")).Select(Json.Map).FirstOrDefault(item => Json.Str(item, "auth_id") == account.Id);
                    if (data != null && !String.IsNullOrWhiteSpace(Json.Str(data, "alias"))) account.Name = Json.Str(data, "alias");
                }
                RememberPriorityAccounts(accounts);
                return accounts;
            }
            finally { refresh.Release(); }
        }

        internal async Task SetAccountPriorityAsync(bool enabled, IEnumerable<string> order)
        {
            if (!await lifecycle.WaitAsync(0)) throw new InvalidOperationException("Wait for the current system change to finish.");
            View.Busy = true; Signal();
            await refresh.WaitAsync();
            Dictionary<string, object> original = null, originalFleet = null;
            try
            {
                Exception failure = null;
                try
                {
                    var options = SettingsStore.Current.Copy();
                    options.ManualPriority = enabled;
                    options.AccountOrder = (order ?? Enumerable.Empty<string>()).Where(id => !String.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
                    options.Validate();
                    if (View.ProxyReady)
                    {
                        original = await Api(Paths.Fleet + "/status?format=json", false);
                        originalFleet = await Api(Paths.Fleet + "/settings", false);
                        if (options.ManualPriority || options.PreferWeeklyQuota)
                            await UpdateWeeklyRoutingAsync(original, options, false);
                        else
                        {
                            var settings = new Dictionary<string, object>(originalFleet); settings["handle_enabled"] = false;
                            await Api(Paths.Fleet + "/settings", HttpMethod.Put, settings);
                            foreach (var account in Json.Items(Json.Get(original, "accounts")).Select(Json.Map))
                                if (Json.Str(account, "auth_id").Length > 0)
                                    await Api(Paths.Fleet + "/annotations/account", new HttpMethod("PATCH"), new { auth_id = Json.Str(account, "auth_id"), scheduler_priority = 0 });
                        }
                    }
                    SettingsStore.Save(options);
                }
                catch (Exception error) { failure = error; }
                if (failure != null)
                {
                    if (original != null && originalFleet != null)
                    {
                        try
                        {
                            foreach (var account in Json.Items(Json.Get(original, "accounts")).Select(Json.Map))
                            {
                                int priority;
                                if (Json.Str(account, "auth_id").Length == 0) continue;
                                Int32.TryParse(Json.Str(account, "scheduler_priority"), out priority);
                                await Api(Paths.Fleet + "/annotations/account", new HttpMethod("PATCH"), new { auth_id = Json.Str(account, "auth_id"), scheduler_priority = priority });
                            }
                            await Api(Paths.Fleet + "/settings", HttpMethod.Put, originalFleet);
                        }
                        catch { View.Error = "Priority update failed and could not be fully restored. Check the connection and retry."; }
                    }
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                }
            }
            finally { refresh.Release(); View.Busy = false; lifecycle.Release(); Signal(); }
        }

        internal async Task AddAccountAsync()
        {
            if (!View.ProxyReady) throw new InvalidOperationException("Start CLIProxy first.");
            var session = await Api("/v0/management/codex-auth-url?is_webui=true", false);
            string url = Json.Str(session, "url"), state = Json.Str(session, "state");
            Uri target;
            if (!Uri.TryCreate(url, UriKind.Absolute, out target) || target.Scheme != "https" || state.Length == 0) throw new InvalidOperationException("Could not get the account sign-in link.");
            Open(url);
            for (int i = 0; i < 150; i++)
            {
                await Task.Delay(2000);
                if (!View.Desired) throw new InvalidOperationException("The system was stopped. Account sign-in was canceled.");
                var status = await Api("/v0/management/get-auth-status?state=" + Uri.EscapeDataString(state), false);
                string outcome = Json.Str(status, "status");
                if (outcome == "ok") { await RefreshAsync(false, false, true, false); return; }
                if (outcome == "error") throw new InvalidOperationException("Account sign-in failed. Please try again.");
            }
            throw new TimeoutException("Account sign-in timed out. You can try connecting again.");
        }

        internal async Task LoginTailscaleAsync()
        {
            if (!File.Exists(Paths.Tailscale)) throw new InvalidOperationException("Install the Tailscale component first.");
            await command(Paths.Tailscale, "login --timeout=15s", 20000);
        }

        internal async Task StopAsync()
        {
            await lifecycle.WaitAsync();
            View.Desired = false; View.Busy = true; View.Error = ""; Stage("Stopping the system");
            try
            {
                await Task.Run(() =>
                {
                    foreach (var process in MatchingProcesses(Paths.ProxyExe))
                    {
                        try { if (proxyStartedHere || SettingsStore.Current.ManageExistingProxy) { process.Kill(); process.WaitForExit(5000); } } finally { process.Dispose(); }
                    }
                });
                if (SettingsStore.Current.UseTailscale && SettingsStore.Current.ExclusiveTailscale) await networkService(false);
                phoneDashboard.Dispose();
                View.ProxyReady = false; View.NetworkReady = false; Stage("SYSTEM STOPPED"); Paths.Log("stack stopped");
            }
            catch (Exception error) { View.Error = Friendly(error); Stage("Shutdown failed"); Paths.Log("stop failed: " + error.GetType().Name); }
            finally { View.Busy = false; lifecycle.Release(); Signal(); }
        }

        internal static void Open(string target) { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        internal static string Friendly(Exception error)
        {
            if (error is AuthException || error is FileNotFoundException || error is TimeoutException) return error.Message;
            if (error is System.ComponentModel.Win32Exception || error is UnauthorizedAccessException) return "Service permission is missing. Open Setup & components and allow the Windows administrator prompt.";
            if (error is HttpRequestException) return "Could not reach the quota service. Try Refresh shortly.";
            if (error is TaskCanceledException) return "The connection timed out. Select Refresh to try again.";
            if (error is InvalidOperationException && error.InnerException is System.ComponentModel.Win32Exception) return "Tailscale service permission is missing. Run its service setup again.";
            return error is InvalidOperationException ? error.Message : "The operation failed. Try reopening the app.";
        }
        public void Dispose() { phoneDashboard.Dispose(); http.Dispose(); if (proxyProcess != null) proxyProcess.Dispose(); }
    }
}
