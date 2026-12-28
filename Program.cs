using System.Net;
using NetPulse.Core;

// Plain console test runner, so tests need no downloaded packages.
int failed = 0, passed = 0;
void Check(bool ok, string name)
{
    if (ok) passed++;
    else { failed++; Console.WriteLine("FAIL: " + name); }
}

// Formatting
Check(Format.Speed(0) == "0.0 KB/s", "zero speed");
Check(Format.Speed(1536) == "1.5 KB/s", "KB speed");
Check(Format.Speed(5 * 1048576) == "5.00 MB/s", "MB speed");
Check(Format.Speed(2.0 * 1073741824) == "2.000 GB/s", "GB speed");
Check(Format.Speed(125000, SpeedUnit.Bits) == "1.00 Mbps", "bits");
Check(Format.Bytes(1024) == "1.0 KB" && Format.Bytes(12) == "12 B", "bytes");
foreach (var v in new double[] { 0, 999 * 1024, 1000 * 1024, 9.96 * 1048576, 999.6 * 1048576, 5e9 })
    Check(Format.Compact(v).Length <= 4, $"compact fits icon: {v} -> {Format.Compact(v)}");

// Accounting
var now = new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc);
var alive = new HashSet<int> { 1, 2 };
var acc = new Accountant(pid => alive.Contains(pid) ? new ProcessIdentity(pid, "app" + pid, "", now) : null);
var none = new Dictionary<int, int>();
List<ProcessUsage> Sample() => acc.Sample(2, now, id => alive.Contains(id.Pid), _ => Presence.Background, none);

acc.Add(1, 1000, false, Protocol.TCP, null, null, now);
acc.Add(1, 500, true, Protocol.TCP, null, null, now);
acc.Add(2, 3000, false, Protocol.UDP, null, null, now);
var s = Sample();
Check(s.Single(p => p.Pid == 1) is { DownRate: 500, UpRate: 250, DownTotal: 1000, UpTotal: 500 }, "per-process rate");
Check(s.Single(p => p.Pid == 2).DownTotal == 3000, "traffic is not shared between processes");
s = Sample();
Check(s.Single(p => p.Pid == 1) is { DownRate: 0, DownTotal: 1000 }, "rate returns to zero, total stays");

acc.Add(1, 700, false, Protocol.TCP, null, null, now);
acc.DiscardPending();
Check(Sample().Single(p => p.Pid == 1).DownTotal == 1000, "paused bytes discarded");

acc.Add(1, 40, false, Protocol.TCP, null, null, now);
alive.Remove(1);
s = Sample();
Check(s.Single(p => p.Pid == 1) is { Presence: Presence.Exited, DownDelta: 40 }, "bytes of exited process are kept");
alive.Add(1);
acc.Add(1, 5, false, Protocol.TCP, null, null, now);
s = Sample();
Check(s.Single(p => p.Pid == 1).DownTotal == 5, "reused PID starts from zero");

acc.Add(99, 10, false, Protocol.TCP, null, null, now);
Check(Sample().Single(p => p.Pid == 99).Name.StartsWith("Exited"), "unresolvable process still counted");
now = now.AddSeconds(61);
Check(Sample().All(p => p.Pid != 99), "exited process removed after a minute");

var tracker = new CounterTracker();
Check(tracker.Delta("a", 100, 100) == (0, 0), "first reading is baseline");
Check(tracker.Delta("a", 150, 120) == (50, 20), "delta");
Check(tracker.Delta("a", 10, 130) == (0, 10), "counter reset");

var window = new RateWindow();
var at = new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc);
(double Down, double Up) r = default;
for (int i = 0; i < 10; i++) r = window.Add(at.AddMilliseconds(i * 100), 100, 10, 0.1);
Check(Math.Abs(r.Down - 1000) < 0.01 && Math.Abs(r.Up - 100) < 0.01, "steady rate at 0.1s");
for (int i = 10; i < 15; i++) r = window.Add(at.AddMilliseconds(i * 100), 0, 0, 0.1);
Check(r.Down == 0, "rate reaches zero within half a second");
Check(window.Add(at.AddSeconds(10), 5000, 0, 5).Down == 1000, "slow interval uses the last sample only");

// ETW payload decoding
byte[] v4 = { 0x34,0x12,0,0, 0xE8,0x03,0,0, 93,184,216,34, 192,168,1,5, 0x01,0xBB, 0xC0,0x00 };
var ev = KernelPayload.Parse(10, v4)!;
Check(ev is { Pid: 0x1234, Bytes: 1000, IsUpload: true, Protocol: Protocol.TCP, IsLoopback: false }, "IPv4 send");
Check(ev.Destination.ToString() == "93.184.216.34:443" && ev.Source.Port == 49152, "endpoints and byte order");
Check(KernelPayload.Parse(43, v4) is { IsUpload: false, Protocol: Protocol.UDP }, "UDP receive");
Check(KernelPayload.Parse(12, v4) == null, "connect events carry no traffic");
Check(KernelPayload.Parse(10, v4.AsSpan(0, 12)) == null, "short payload rejected");
var v6 = new byte[44];
v6[0] = 7; v6[4] = 9; v6[23] = 1; v6[39] = 1; // ::1 to ::1
Check(KernelPayload.Parse(27, v6) is { Pid: 7, Bytes: 9, IsLoopback: true }, "IPv6 loopback");

// History
var db = Path.Combine(Path.GetTempPath(), $"netpulse-{Guid.NewGuid():N}.db");
var utc = TimeZoneInfo.Utc;
var monday = new DateTime(2026, 1, 5, 10, 30, 0, DateTimeKind.Utc);
using (var h = new HistoryStore(db))
{
    h.AddTotal(monday, 100, 10);
    h.AddTotal(monday.AddHours(1), 200, 20);
    h.AddTotal(monday.AddDays(1), 300, 30);
    h.AddApp(monday, "=cmd ব্রাউজার", @"C:\a ""b"".exe", 50, 5);
    Check(h.TotalSince(monday.AddDays(-1)) == (600, 60), "unflushed totals counted");
    h.Flush();
    h.AddTotal(monday, 1, 1);
    h.Flush();
    var hours = h.Query(Period.Hourly, monday.AddDays(-1), utc, DayOfWeek.Monday);
    Check(hours.Count == 3 && hours[0].Down == 101, "hourly upsert");
    Check(h.Query(Period.Daily, monday.AddDays(-1), utc, DayOfWeek.Monday).Count == 2, "daily");
    Check(h.Query(Period.Weekly, monday.AddDays(-1), utc, DayOfWeek.Monday).Single().Down == 601, "weekly");
    Check(h.Apps(monday.AddDays(-1)).Single() is { Down: 50, Name: "=cmd ব্রাউজার" }, "unicode app name round trip");
    var csv = h.ExportCsv(monday.AddDays(-1));
    Check(csv.Contains("\"'=cmd ব্রাউজার\"") && csv.Contains("\"C:\\a \"\"b\"\".exe\""), "CSV escaping");
}
using (var h = new HistoryStore(db))
{
    Check(h.TotalSince(monday.AddDays(-1)) == (601, 61), "data persists");
    h.Clear();
    Check(h.TotalSince(monday.AddDays(-1)) == (0, 0), "reset");
}
File.Delete(db);

// Data plan
Check(Plan.Period(new DateTime(2026, 12, 27), 1) == (new DateTime(2026, 12, 1), new DateTime(2027, 1, 1)), "period, day 1");
Check(Plan.Period(new DateTime(2027, 1, 4), 15) == (new DateTime(2026, 12, 15), new DateTime(2027, 1, 15)), "period crosses year");
Check(Plan.Period(new DateTime(2027, 2, 28), 31) == (new DateTime(2027, 2, 28), new DateTime(2027, 3, 31)), "short month");
Check(Plan.Threshold(0, 0) == 0 && Plan.Threshold(8L << 30, 10) == 80 && Plan.Threshold(10L << 30, 10) == 100, "thresholds");
var planDb = Path.Combine(Path.GetTempPath(), $"netpulse-{Guid.NewGuid():N}.db");
var day = new DateTime(2026, 12, 1);
using (var h = new HistoryStore(planDb))
{
    Check(Plan.Check(h, day, 9L << 30, 10) != null && Plan.Check(h, day, 9L << 30, 10) == null, "80% warns once");
    var detector = new NewAppDetector(h);
    Check(detector.Observe("a", @"C:\a.exe", monday) == null, "learning period is quiet");
    Check(detector.Observe("b", @"C:\b.exe", monday.AddHours(25)) != null, "new app reported");
}
using (var h = new HistoryStore(planDb))
{
    Check(Plan.Check(h, day, 9L << 30, 10) == null && Plan.Check(h, day, 11L << 30, 10) != null, "warning remembered, 100% follows");
    var detector = new NewAppDetector(h);
    Check(detector.Observe("b", @"c:\B.EXE", monday.AddHours(26)) == null, "known app remembered, any case");
}
File.Delete(planDb);

// Speed test against a stand-in server
var quick = new SpeedTest(new FakeServer()) { Duration = TimeSpan.FromMilliseconds(600), Warmup = TimeSpan.FromMilliseconds(100) };
var speed = await quick.Run(null, CancellationToken.None);
Check(speed is { DownBytesPerSecond: > 0, UpBytesPerSecond: > 0, BytesUsed: > 0 }, "speed test measures both ways");
try { await new SpeedTest(new FakeServer(fail: true)).Run(null, CancellationToken.None); Check(false, "server error"); }
catch (HttpRequestException) { Check(true, "server error"); }
using (var stopped = new CancellationTokenSource(100))
{
    try { await new SpeedTest(new FakeServer()).Run(null, stopped.Token); Check(false, "cancel"); }
    catch (OperationCanceledException) { Check(true, "cancel"); }
}

// Alerts
var alerts = new AlertEvaluator();
var cfg = new Settings { AlertDownloadMBps = 1, AlertDailyGB = 1, AlertSustainSeconds = 5 };
var t = new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc);
var apps = Array.Empty<ProcessUsage>();
Check(alerts.Evaluate(cfg, 2e6, 0, apps, 0, t).Count == 0, "waits for sustain");
Check(alerts.Evaluate(cfg, 2e6, 0, apps, 0, t.AddSeconds(5)).Count == 1, "fires");
Check(alerts.Evaluate(cfg, 2e6, 0, apps, 0, t.AddSeconds(60)).Count == 0, "cooldown");
Check(alerts.Evaluate(cfg, 0, 0, apps, 2L << 30, t).Count == 1, "daily limit");
Check(alerts.Evaluate(cfg, 0, 0, apps, 2L << 30, t.AddMinutes(30)).Count == 0, "daily limit once");

// Settings
var file = Path.GetTempFileName();
new Settings { RefreshMilliseconds = 1, Unit = SpeedUnit.MB }.Save(file);
Check(Settings.Load(file) is { RefreshMilliseconds: 100, Unit: SpeedUnit.MB }, "save, clamp, load");
new Settings { Overlay = OverlayMode.Taskbar, OverlayOpacity = 0, OverlayTaskbarGap = -5 }.Save(file);
Check(Settings.Load(file) is { Overlay: OverlayMode.Taskbar, OverlayOpacity: 0.3, OverlayTaskbarGap: 0, OverlayLeft: null }, "overlay settings");
File.WriteAllText(file, "{broken");
Check(Settings.Load(file).RefreshMilliseconds == 1000, "corrupt settings give defaults");
File.Delete(file);

Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

sealed class FakeServer : HttpMessageHandler
{
    readonly bool _fail;
    public FakeServer(bool fail = false) => _fail = fail;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        await Task.Delay(20, token);
        return new HttpResponseMessage(_fail ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK)
        { Content = new ByteArrayContent(new byte[100_000]) };
    }
}
