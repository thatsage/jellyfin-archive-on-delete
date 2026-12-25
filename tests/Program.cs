using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.ArchiveOnDelete;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.DependencyInjection; // PR19 cold-start warmup (extension methods)
using Microsoft.Extensions.Logging;
using static Helpers;
using HU = Helpers;

// ============ harness plumbing (top-level) ============
int pass = 0, fail = 0;
var failures = new List<string>();
void Check(string name, bool ok, string detail = "")
{
    Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (ok || detail.Length == 0 ? "" : " :: " + detail));
    if (ok) pass++; else { fail++; failures.Add(name); }
}
void Test(string name, Action body)
{
    try { body(); }
    catch (Exception ex) { var e2 = ex.InnerException ?? ex; if (name.StartsWith("R5") || name.StartsWith("R10") || name.StartsWith("T3b") || name.StartsWith("T6") || name.StartsWith("D2") || name.StartsWith("D3") || name.StartsWith("AC")) Console.WriteLine(e2.ToString()); Check(name, false, e2.GetType().Name + ": " + e2.Message.Split('\n')[0]); }
}

object MakeProxy(Type iface, Func<MethodInfo, object[], object> fn)
{
    var p = DispatchProxy.Create(iface, typeof(Handler));
    ((Handler)p).Fn = fn;
    return p;
}
ILogger<T> LoggerFor<T>() => (ILogger<T>)MakeProxy(typeof(ILogger<>).MakeGenericType(typeof(T)), (m, a) => m.Name == "IsEnabled" ? (object)false : null);
// Captures warning+ logs into sink (joined state/args) - lets tests assert that a
// swallowed provider failure SURFACED instead of passing silently.
ILogger<T> WarnLogger<T>(List<string> sink) => (ILogger<T>)MakeProxy(typeof(ILogger<>).MakeGenericType(typeof(T)), (m, a) =>
{
    if (m.Name == "Log" && a is object[] args && args.Length > 0
        && args[0] is Microsoft.Extensions.Logging.LogLevel lv && lv >= Microsoft.Extensions.Logging.LogLevel.Warning)
        sink.Add(string.Join(" | ", args.Skip(1).Select(x => x?.ToString() ?? "")));
    return m.Name == "IsEnabled" ? (object)false : null;
});



PluginConfiguration UseConfig(Action<PluginConfiguration> setup = null)
{
    var p = (Plugin)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Plugin));
    var cfg = new PluginConfiguration();
    setup?.Invoke(cfg);
    typeof(MediaBrowser.Common.Plugins.BasePlugin<PluginConfiguration>)
        .GetProperty("Configuration", BindingFlags.Public | BindingFlags.Instance).SetValue(p, cfg);
    typeof(Plugin).GetField("<Instance>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static).SetValue(null, p);
    return cfg;
}

var tmpRoot = Path.Combine(Path.GetTempPath(), "aod-r3-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tmpRoot);

Env MakeEnv(bool watched = true, Action<PluginConfiguration> cfg = null, BaseItem item = null, Func<string, bool> sees = null, string data = null, Func<MethodInfo, object[], object> libOverride = null, StubRegistry reg = null, Func<MethodInfo, object[], object> userOverride = null, Func<MethodInfo, object[], object> sessOverride = null, bool? persistResult = null, Func<ILibraryManager, IUserDataManager, IUserManager, StubRegistry, ISessionManager, ILogger<StubService>, StubService> svcFactory = null, IEnumerable<User> users = null, Func<Guid, string, bool> permits = null, IEnumerable<BaseItem> items = null)
{
    UseConfig(cfg);
    data ??= Path.Combine(tmpRoot, Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    reg ??= new StubRegistry(data);
    // multi-user fidelity: env.User stays the first user (every existing test relies on
    // it); extraUsers register additional principals. permits (userId, itemId) -> bool,
    // when provided, backs the user-scoped GetItemById overload exactly like Jellyfin's
    // permission-filtered lookup (the single-arg overload keeps the Sees behaviour).
    var allUsers = new List<User> { HU.NewUser() };
    if (users != null) allUsers.AddRange(users);
    var env = new Env { Reg = reg, Data = data, Sees = sees ?? (_ => true), User = allUsers[0], Users = allUsers };
    // query fidelity: `items` turns the default GetItemList fake into a real pool -
    // IncludeItemTypes and AncestorIds (generic parent-chain walk) are honoured, so a
    // production query built around the wrong ids/types comes back empty instead of
    // being silently absorbed. Null items keeps the legacy single-item behaviour.
    var pool = items != null ? items.ToList() : (item != null ? new List<BaseItem> { item } : null);
    var lib = MakeProxy(typeof(ILibraryManager), libOverride ?? ((m, a) =>
    {
        // default: one fake library covering the whole test tree (items always live under it)
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (pool == null) return null;
        if (m.Name == "GetItemList")
        {
            var q = a[0] as MediaBrowser.Controller.Entities.InternalItemsQuery;
            if (q == null) return pool.ToList();
            var res = pool;
            if (q.IncludeItemTypes is { Length: > 0 } types)
                res = res.Where(i => types.Any(t => KindOfQ(i) == t)).ToList();
            if (q.AncestorIds is { Length: > 0 } anc)
                res = res.Where(i => AncsQ(i, pool).Any(x => anc.Contains(x))).ToList();
            return res.ToList();
        }
        if (m.Name == "GetItemById")
        {
            if (!(a[0] is Guid g)) return null;
            var hit = pool.FirstOrDefault(x => x.Id == g);
            if (hit == null) return null;
            if (permits != null && a.Length > 1 && a[1] is User req)
                return permits(req.Id, hit.Id.ToString()) ? hit : null;
            return env.Sees(hit.Id.ToString()) ? hit : null;
        }
        return null;
    }));
    var ud = MakeProxy(typeof(IUserDataManager), (m, a) => m.Name == "GetUserData" ? (watched ? NewUserData(true) : NewUserData(false)) : null);
    var usersProxy = userOverride != null ? MakeProxy(typeof(IUserManager), userOverride)
        : MakeProxy(typeof(IUserManager), (m, a) =>
            m.Name == "GetUserById" ? allUsers.FirstOrDefault(u => u.Id.Equals(a[0]))
            : m.Name == "GetUsers" ? allUsers.ToList() : null);
    var sessions = (ISessionManager)(sessOverride != null
        ? MakeProxy(typeof(ISessionManager), sessOverride)
        : MakeProxy(typeof(ISessionManager), (m, a) => m.Name == "GetSessions" ? Activator.CreateInstance(typeof(List<>).MakeGenericType(m.ReturnType.GetGenericArguments()[0])) : null));
    env.Sessions = sessions;
    TestStubService.PersistPinned = persistResult;
    env.Svc = svcFactory != null
        ? svcFactory((ILibraryManager)lib, (IUserDataManager)ud, (IUserManager)usersProxy, reg, sessions, LoggerFor<StubService>())
        : persistResult.HasValue
            ? new TestStubService((ILibraryManager)lib, (IUserDataManager)ud, (IUserManager)usersProxy, reg, sessions, LoggerFor<StubService>(), persistResult.Value)
            : new StubService((ILibraryManager)lib, (IUserDataManager)ud, (IUserManager)usersProxy, reg, sessions, LoggerFor<StubService>());
    return env;
}
FakeMovie MovieFile(string path, string name = "T")
{
    var m = new FakeMovie();
    m.Id = Guid.NewGuid();
    m.Name = name;
    m.Path = path;
    m.DateCreated = DateTime.UtcNow.AddSeconds(1); // postdates any stub in the fulfilment tests (created just before)
    return m;
}
void PutEntry(StubRegistry reg, string itemId, string path, string state, string opId, DateTime? stubbedAt = null)
{
    var e = new StubEntry
    {
        ItemId = itemId, Title = "T", Path = path, State = state, OpId = opId, Kind = "movie",
        StubbedAt = (stubbedAt ?? DateTime.UtcNow).ToString("o")
    };
    reg.Put(e);
    reg.Save();
}
void WriteStub(string path, string opId) => File.WriteAllBytes(path, StubFormat.Build(opId, "body"));
string EntryState(StubRegistry reg, string path)
    => reg.Snapshot().FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase))?.State;
// Pin the user-facing repair summary (dashboard string, built once in RepairIndicators):
// every counter-asserting repair test also pins the wording, so a silent reword fails.
void CheckRepairMsg(string name, (int Checked, int Repaired, int Partial, int Unresolved, string Message) r)
    => Check(name + " summary message pinned", r.Message == $"Checked {r.Checked} item(s) - {r.Repaired} repaired, {r.Partial} partially archived, {r.Unresolved} unresolved", r.Message);

// A5 purge-age gate: OFF for the suite - the immediate re-delete tests (R6, PD165a/f)
// pin purge semantics, not the gate; the dedicated A5 pin test sets the real value.
StubOnDeleteFilter.MinStubAge = TimeSpan.Zero;

// ---- HTTP fakes ----
HttpContext MakeHttpContext(StubService svc, string urlPath, string method, string queryIds = null, bool apiKey = false, bool authed = true, Guid? userId = null, string userName = "tester", bool nameIdOnly = false)
{
    var ctx = new DefaultHttpContext();
    PropSet(ctx.Request, "Path", new PathString(urlPath));
    PropSet(ctx.Request, "Method", method);
    if (queryIds != null)
        ctx.Features.Set<IQueryFeature>(new TestQueryFeature(new Dictionary<string, StringValues> { ["ids"] = queryIds }));
    var prov = new MapProvider();
    prov.Map(typeof(StubService), svc);
    prov.Map(typeof(ILogger<StubOnDeleteFilter>), LoggerFor<StubOnDeleteFilter>());
    ctx.RequestServices = prov;
    if (authed)
    {
        var claims = new List<Claim>();
        // Jellyfin 13 layout: GUID in internal Jellyfin-UserId / Jellyfin-IsApiKey claims while
        // ClaimTypes.NameIdentifier carries the USERNAME. nameIdOnly reproduces that quirk.
        if (apiKey) { claims.Add(new Claim("Jellyfin-IsApiKey", "true")); claims.Add(new Claim("IsApiKey", "true")); }
        else if (userId != null)
        {
            if (!nameIdOnly) claims.Add(new Claim("Jellyfin-UserId", userId.Value.ToString()));
            claims.Add(new Claim(ClaimTypes.NameIdentifier, nameIdOnly ? userName : userName));
        }
        var ident = new ClaimsIdentity(claims, apiKey ? "Jellyfin.ApiKey" : "test-auth");
        PropSet(ctx, "User", new ClaimsPrincipal(ident));
    }
    return ctx;
}
VerdictBox Evaluate(StubService svc, HttpContext http, string itemId)
{
    var mi = typeof(StubOnDeleteFilter).GetMethod("Evaluate", BindingFlags.NonPublic | BindingFlags.Static);
    return new VerdictBox(mi.Invoke(null, new object[] { http, svc, itemId }));
}
List<string> BulkBlocked(StubService svc, HttpContext http)
{
    var mi = typeof(StubOnDeleteFilter).GetMethod("BulkBlocked", BindingFlags.NonPublic | BindingFlags.Static);
    var ids = (http.Request.Query["ids"].ToString() ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    return ((IEnumerable<string>)mi.Invoke(null, new object[] { svc, http, ids })).ToList();
}
object RunBulk(StubService svc, HttpContext http, string[] ids) // drive the real batch pipeline
{
    var mi = typeof(StubOnDeleteFilter).GetMethod("RunBulk", BindingFlags.NonPublic | BindingFlags.Static);
    return mi.Invoke(null, new object[] { svc, http, LoggerFor<StubOnDeleteFilter>(), ids });
}
string BulkText(object res) => res is Microsoft.AspNetCore.Mvc.ObjectResult o ? (string)o.Value : "";
int BulkStatus(object res) => res is Microsoft.AspNetCore.Mvc.ObjectResult o ? o.StatusCode ?? -1
    : res is Microsoft.AspNetCore.Mvc.StatusCodeResult s ? s.StatusCode : -1;
string BigFile(string path, int bytes = 400000)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path));
    var rnd = new Random(7); var arr = new byte[bytes]; rnd.NextBytes(arr);
    File.WriteAllBytes(path, arr);
    return path;
}

// Locate the plugin's configPage.html by walking up from the test binary (CI + dev tree).
string FindConfigPage()
{
    var d = AppContext.BaseDirectory;
    for (var i = 0; i < 6 && d != null; i++) { var c = Path.Combine(d, "Configuration", "configPage.html"); if (File.Exists(c)) return File.ReadAllText(c); d = Path.GetDirectoryName(d); }
    return null;
}

// ================= core service regressions =================
Test("T1a unstub refuses op-id mismatch (file survives)", () =>
{
    var env = MakeEnv();
    var pth = Path.Combine(env.Data, "real.mkv");
    WriteStub(pth, "other-op");
    PutEntry(env.Reg, Guid.NewGuid().ToString(), pth, "stubbed", "my-op");
    var (ok, msg) = env.Svc.UnstubItem(env.Reg.Snapshot()[0].ItemId, false);
    Check("T1a refused", !ok, msg);
    Check("T1a file intact", File.Exists(pth));
    Check("T1a state unchanged", EntryState(env.Reg, pth) == "stubbed");
});
Test("T1b unstub refuses when a real video sits at the path", () =>
{
    var env = MakeEnv();
    var pth = BigFile(Path.Combine(env.Data, "real.mkv"), 300000);
    PutEntry(env.Reg, Guid.NewGuid().ToString(), pth, "stubbed", "my-op");
    var (ok, _) = env.Svc.UnstubItem(env.Reg.Snapshot()[0].ItemId, false);
    Check("T1b refused", !ok);
    Check("T1b video intact", new FileInfo(pth).Length == 300000);
});
Test("T1c unstub succeeds on verified matching stub", () =>
{
    var env = MakeEnv();
    var pth = Path.Combine(env.Data, "real.mkv");
    WriteStub(pth, "my-op");
    var id = Guid.NewGuid().ToString();
    PutEntry(env.Reg, id, pth, "stubbed", "my-op");
    var (ok, msg) = env.Svc.UnstubItem(id, false);
    Check("T1c ok", ok, msg);
    Check("T1c stub gone", !File.Exists(pth));
    Check("T1c awaiting restoration (unstub is NOT restoration)", EntryState(env.Reg, pth) == "awaiting-restoration", EntryState(env.Reg, pth) ?? "null");
});
Test("T3 journal failure reported (not swallowed)", () =>
{
    var blocker = Path.Combine(tmpRoot, "blocker-" + Guid.NewGuid().ToString("N"));
    File.WriteAllText(blocker, "file, not folder");
    var ok = StubJournal.Upsert(blocker, new JournalEntry { OpId = "opX" });
    Check("T3 false on failure", !ok);
});
Test("T3b full stub cycle commits, second stub idempotent-refused", () =>
{
    var env = MakeEnv(item: null);
    var pth = BigFile(Path.Combine(env.Data, "cyc.mkv"), 500000);
    var item = MovieFile(pth);
    var env2 = MakeEnv(item: item, data: env.Data);
    // replace registry with the shared one: rebuild env manually is overkill - use env2's own registry on same dir
    var r = env2.Svc.StubItemCore(item);
    Check("T3b stubbed ok", r.ok, r.message);
    Check("T3b magic stub on disk", StubFormat.Inspect(pth).Kind.ToString() == "Confirmed");
    Check("T3b registry stubbed", EntryState(env2.Reg, pth) == "stubbed");
    var r2 = env2.Svc.StubItemCore(item);
    Check("T3b idempotent refusal", !r2.ok && r2.message.Contains("Already stubbed"), r2.message);
});
Test("T4 corrupted registry quarantined + lockout survives restart", () =>
{
    var data = Path.Combine(tmpRoot, "corr-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    File.WriteAllText(Path.Combine(data, "registry.json"), "{ this is not json !!!");
    var reg = new StubRegistry(data);
    Check("T4 flag", reg.CorruptionDetected);
    Check("T4 quarantined copy", Directory.GetFiles(data, "registry.json.corrupt-*").Length == 1);
    Check("T4 marker written", File.Exists(Path.Combine(data, "registry.corruption.lock")));
    var pth = BigFile(Path.Combine(data, "v.mkv"), 100000);
    var item = MovieFile(pth);
    var svc = MakeEnv(data: data, item: item).Svc;
    var r = svc.StubItemCore(item);
    Check("T4 stub blocked", !r.ok && r.message.Contains("corrupted"), r.message);
    Check("T4 file untouched", File.Exists(pth));
    // restart simulation: a NEW registry instance on the same folder must stay locked out
    var reg2 = new StubRegistry(data);
    Check("T4 lockout survives restart", reg2.CorruptionDetected);
    Check("T4 resolve without restored json refused", !reg2.ResolveCorruption());
    File.WriteAllText(Path.Combine(data, "registry.json"), "[]");
    Check("T4 resolve after restore ok", reg2.ResolveCorruption());
    Check("T4 flag cleared", !reg2.CorruptionDetected);
    var reg3 = new StubRegistry(data);
    Check("T4 still clear after second restart", !reg3.CorruptionDetected);
});
Test("T4b migration aborts without backup", () =>
{
    var data = Path.Combine(tmpRoot, "mig-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    File.WriteAllText(Path.Combine(data, "registry.json"), "[{\"ItemId\":\"a1\",\"Title\":\"Old\",\"Path\":\"M:\\\\Old.mkv\",\"OriginalSize\":10,\"State\":\"stubbed\"}]");
    Directory.CreateDirectory(Path.Combine(data, "registry.json.pre-v2.bak")); // blocks File.Copy
    var reg = new StubRegistry(data);
    Check("T4b warning", !string.IsNullOrEmpty(reg.MigrationWarning));
    Check("T4b original intact", File.ReadAllText(Path.Combine(data, "registry.json")).Contains("Old"));
});
Test("T6a crash after swap -> recovers to stubbed, journal cleared", () =>
{
    var data = Path.Combine(tmpRoot, "r6a-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "v.mkv");
    WriteStub(pth, "opA");
    var id = Guid.NewGuid().ToString();
    var reg = new StubRegistry(data);
    PutEntry(reg, id, pth, "stubbing", "opA");
    StubJournal.Upsert(data, new JournalEntry { OpId = "opA", Phase = JournalPhase.Preparing, Action = "stub", ItemId = id, Path = pth, TempPath = pth + ".aod-opA.tmp", CreatedAt = DateTime.UtcNow.ToString("o") });
    var svc = MakeEnv(data: data, reg: reg).Svc; // constructor runs Reconcile
    Check("T6a stubbed", EntryState(reg, pth) == "stubbed", EntryState(reg, pth) ?? "null");
    Check("T6a journal cleared", StubJournal.Load(data).Count == 0);
});
Test("T6b missing file -> missing (never 'restored')", () =>
{
    var data = Path.Combine(tmpRoot, "r6b-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "gone.mkv");
    var reg = new StubRegistry(data);
    PutEntry(reg, "mid", pth, "stubbed", "opB");
    _ = MakeEnv(data: data, reg: reg).Svc;
    Check("T6b missing", EntryState(reg, pth) == "missing", EntryState(reg, pth) ?? "null");
});
Test("T6c foreign temp preserved + journal retained", () =>
{
    var data = Path.Combine(tmpRoot, "r6c-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "orig.mkv"), 200000);
    var temp = pth + ".aod-opC.tmp";
    File.WriteAllText(temp, "unrelated content, definitely not our stub marker");
    var reg = new StubRegistry(data);
    PutEntry(reg, "cid", pth, "stubbing", "opC");
    StubJournal.Upsert(data, new JournalEntry { OpId = "opC", Phase = JournalPhase.Preparing, Action = "stub", ItemId = "cid", Path = pth, TempPath = temp, CreatedAt = DateTime.UtcNow.ToString("o") });
    _ = MakeEnv(data: data, reg: reg).Svc;
    Check("T6c temp preserved", File.Exists(temp));
    Check("T6c journal retained", StubJournal.Load(data).Count == 1);
});
Test("T8a session lookup failure -> refuses", () =>
{
    var env = MakeEnv();
    var svcNoSess = new StubService((ILibraryManager)MakeProxy(typeof(ILibraryManager), (m, a) => null),
        (IUserDataManager)MakeProxy(typeof(IUserDataManager), (m, a) => null),
        (IUserManager)MakeProxy(typeof(IUserManager), (m, a) => new List<User>()),
        env.Reg, null, LoggerFor<StubService>());
    var item = MovieFile(BigFile(Path.Combine(env.Data, "f8a.mkv"), 300000));
    Check("T8a IsPlayingNow true on error", svcNoSess.IsPlayingNow(item));
});
Test("T8b library failure -> refuses, file untouched", () =>
{
    var env = MakeEnv(item: null, libOverride: (m, a) => null); // GetItemList -> null => CountItemsWithPath -1
    var pth = BigFile(Path.Combine(env.Data, "f8b.mkv"), 300000);
    var item = MovieFile(pth);
    var svc = MakeEnv(item: item, libOverride: (m, a) => null).Svc;
    var r = svc.StubItemCore(item);
    Check("T8b refused", !r.ok && (r.message.Contains("Cannot verify") || r.message.Contains("fail closed")), r.message);
    Check("T8b untouched", File.Exists(pth));
});
// ================= delete-filter verdicts =================
Test("T5a eligible watched movie -> Stub (non-admin with delete rights)", () =>
{
    var env = MakeEnv(item: null);
    var item = MovieFile(BigFile(Path.Combine(env.Data, "f5a.mkv"), 400000));
    var e2 = MakeEnv(item: item);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("T5a Stub", v.Kind == "Stub", v.Kind + " " + v.Message);
});
Test("T5b ambiguous + watched -> Indeterminate (fail closed)", () =>
{
    var item = MovieFile(BigFile(Path.Combine(MakeEnv().Data, "f5b.mkv"), 5000));
    var e2 = MakeEnv(item: item);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("T5b Indeterminate", v.Kind == "Indeterminate", v.Kind);
});
Test("T5c ambiguous + unwatched -> also refused (uncertain never deletes)", () =>
{
    var data = Path.Combine(tmpRoot, "r5c-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "f5c.mkv"), 5000));
    var e2 = MakeEnv(watched: false, item: item, data: data);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("T5c Indeterminate", v.Kind == "Indeterminate", v.Kind);
    Check("T5c file intact", File.Exists(item.Path));
});
Test("T5d series container in scope -> batch verdict, never a native delete", () =>
{
    var data = Path.Combine(tmpRoot, "r5d-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var s = new FakeSeries();
    s.Id = Guid.NewGuid(); s.Name = "Show"; s.Path = Path.Combine(data, "Show");
    var e2 = MakeEnv(item: s, data: data);
    var http = MakeHttpContext(e2.Svc, "/Items/" + s.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, s.Id.ToString());
    Check("T5d ArchiveContainer verdict", v.Kind == "ArchiveContainer", v.Kind);
});
Test("R1 non-admin WITHOUT delete rights -> fall through, file untouched", () =>
{
    var data = Path.Combine(tmpRoot, "r1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "r1.mkv"), 300000));
    item.CanDeleteResult = false;
    var e2 = MakeEnv(item: item, data: data);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("R1 NotApplicable", v.Kind == "NotApplicable", v.Kind);
    Check("R1 file intact", File.Exists(item.Path));
});
Test("R2 non-admin WITH delete rights -> Stub, attributed archive succeeds", () =>
{
    var data = Path.Combine(tmpRoot, "r2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "r2.mkv"), 400000));
    var e2 = MakeEnv(item: item, data: data);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("R2 Stub", v.Kind == "Stub", v.Kind);
    var (ok, msg) = e2.Svc.StubItemCoreForUser(item, Initiator.FromUser(e2.User.Id.ToString()));
    Check("R2 archived", ok, msg);
    Check("R2 stub on disk", StubFormat.Inspect(item.Path).IsConfirmedStub);
});
Test("R3 forged/inaccessible item id -> NotApplicable (core 404s)", () =>
{
    var data = Path.Combine(tmpRoot, "r3-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "r3.mkv"), 300000));
    var e2 = MakeEnv(item: item, data: data, sees: _ => false);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("R3 NotApplicable", v.Kind == "NotApplicable", v.Kind);
});
Test("R4 API-key caller handled like upstream (no user, unscoped)", () =>
{
    var data = Path.Combine(tmpRoot, "r4-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "r4.mkv"), 400000));
    var e2 = MakeEnv(item: item, data: data);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", apiKey: true);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("R4 Stub", v.Kind == "Stub", v.Kind);
});
Test("R5 bulk DELETE: in-scope target is batch-handled (never native); unknown ids pass", () =>
{
    var data = Path.Combine(tmpRoot, "r5-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "r5.mkv"), 400000));
    var e2 = MakeEnv(item: item, data: data);
    var unknown = Guid.NewGuid().ToString();
    var h1 = MakeHttpContext(e2.Svc, "/Items", "DELETE", queryIds: unknown + "," + item.Id, userId: e2.User.Id);
    Check("R5 one blocked", BulkBlocked(e2.Svc, h1).Count == 1);
    var h2 = MakeHttpContext(e2.Svc, "/Items", "DELETE", queryIds: unknown, userId: e2.User.Id);
    Check("R5 none blocked", BulkBlocked(e2.Svc, h2).Count == 0);
    var h3 = MakeHttpContext(e2.Svc, "/Items", "DELETE", queryIds: item.Id.ToString(), authed: false);
    Check("R5 unauthenticated never blocked (core 401s)", BulkBlocked(e2.Svc, h3).Count == 0);
});
Test("R6 second delete of a verified archive purges it (tombstone, re-requestable) - real media never", () =>
{
    var data = Path.Combine(tmpRoot, "r6-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "r6.mkv"), 400000);
    var item = MovieFile(pth);
    var e2 = MakeEnv(item: item, data: data);
    var id = item.Id.ToString();
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v1 = Evaluate(e2.Svc, http, id);
    Check("R6 first delete -> Stub verdict", v1.Kind == "Stub", v1.Kind);
    var (ok1, m1) = e2.Svc.StubItemCoreForUser(item, Initiator.FromUser(e2.User.Id.ToString()));
    Check("R6 first delete archived", ok1 && StubFormat.Inspect(pth).IsConfirmedStub, m1);
    // second delete of the VERIFIED archive purges it (reuses the purge logic)
    var v2 = Evaluate(e2.Svc, http, id);
    Check("R6 second delete -> Purge verdict", v2.Kind == "Purge", v2.Kind);
    var (ok2, m2) = e2.Svc.PurgeItemForUser(id, Initiator.FromUser(e2.User.Id.ToString()));
    Check("R6 purged", ok2 && !File.Exists(pth), m2);
    Check("R6 tombstoned (re-requestable)", EntryState(e2.Reg, pth) == "deleted", EntryState(e2.Reg, pth) ?? "null");
    Check("R6 registry record retained", e2.Reg.FindByItem(id) != null);
});
Test("R7 admin purge tombstones; a delete after purge removes the leftover entry entry-only (never native)", () =>
{
    var data = Path.Combine(tmpRoot, "r7-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "r7.mkv");
    WriteStub(pth, "opR7");
    var item = MovieFile(pth);
    var e2 = MakeEnv(item: item, data: data);
    var id = item.Id.ToString();
    PutEntry(e2.Reg, id, pth, "stubbed", "opR7");
    var (ok1, m1) = e2.Svc.PurgeItem(id);
    Check("R7 purged", ok1, m1);
    Check("R7 stub gone", !File.Exists(pth));
    Check("R7 tombstoned", EntryState(e2.Reg, pth) == "deleted");
    var (ok2, _) = e2.Svc.PurgeItem(id);
    Check("R7 double purge refused", !ok2);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("R7 delete after purge -> EntryRemove verdict (tombstoned retry never falls through to native)", v.Kind == "EntryRemove", v.Kind);
});
Test("R8 unwatched + RequireWatched -> Refused 409, file kept", () =>
{
    var data = Path.Combine(tmpRoot, "r8-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "r8.mkv"), 400000));
    var e2 = MakeEnv(watched: false, item: item, data: data, cfg: c => c.RequireWatched = true); // explicit gate pin
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("R8 Refused", v.Kind == "Refused", v.Kind);
    Check("R8 kept", File.Exists(item.Path));
});
Test("R9 library selection: scope gates kind toggles, containers and foreign libs", () =>
{
    var data = Path.Combine(tmpRoot, "r9-" + Guid.NewGuid().ToString("N"));
    var libA = Path.Combine(data, "LibA"); var libB = Path.Combine(data, "LibB");
    Directory.CreateDirectory(libA); Directory.CreateDirectory(libB);
    var libId = Guid.NewGuid().ToString();
    var folder = new Folder(); folder.Path = libA;
    var movieA = MovieFile(BigFile(Path.Combine(libA, "Movies", "a.mkv"), 400000));
    var e2 = MakeEnv(item: movieA, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = libId; },
        libOverride: (m, a) =>
        {
            if (m.Name == "GetItemById")
            {
                if (a[0] is Guid g && g.ToString() == libId) return folder;
                return movieA;
            }
            return null;
        });
    var httpA = MakeHttpContext(e2.Svc, "/Items/" + movieA.Id, "DELETE", userId: e2.User.Id);
    Check("R9 in-libA movie -> Stub", Evaluate(e2.Svc, httpA, movieA.Id.ToString()).Kind == "Stub");
    var movieB = MovieFile(BigFile(Path.Combine(libB, "b.mkv"), 400000));
    var e3 = MakeEnv(item: movieB, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = libId; },
        libOverride: (m, a) => m.Name == "GetItemById" ? (a[0] is Guid g && g.ToString() == libId ? folder : movieB) : null);
    var httpB = MakeHttpContext(e3.Svc, "/Items/" + movieB.Id, "DELETE", userId: e3.User.Id);
    Check("R9 foreign-lib movie -> NotApplicable", Evaluate(e3.Svc, httpB, movieB.Id.ToString()).Kind == "NotApplicable");
    var ep = new FakeEpisode(); ep.Id = Guid.NewGuid(); ep.Name = "E1"; ep.Path = BigFile(Path.Combine(libA, "Show", "e1.mkv"), 100000);
    var e4 = MakeEnv(item: ep, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = libId; }, // StubEpisodes stays false
        libOverride: (m, a) => m.Name == "GetItemById" ? (a[0] is Guid g && g.ToString() == libId ? folder : ep) : null);
    var httpE = MakeHttpContext(e4.Svc, "/Items/" + ep.Id, "DELETE", userId: e4.User.Id);
    Check("R9 episode in-libA -> Stub despite toggle off", Evaluate(e4.Svc, httpE, ep.Id.ToString()).Kind == "Stub");
    var s = new FakeSeries(); s.Id = Guid.NewGuid(); s.Name = "Show"; s.Path = Path.Combine(libA, "Show");
    var e5 = MakeEnv(item: s, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = libId; },
        libOverride: (m, a) => m.Name == "GetItemById" ? (a[0] is Guid g && g.ToString() == libId ? folder : s) : null);
    var httpS = MakeHttpContext(e5.Svc, "/Items/" + s.Id, "DELETE", userId: e5.User.Id);
    Check("R9 in-libA series -> ArchiveContainer batch", Evaluate(e5.Svc, httpS, s.Id.ToString()).Kind == "ArchiveContainer");
});
Test("R10 generic video + legacy toggles still work (no library ids)", () =>
{
    var data = Path.Combine(tmpRoot, "r10-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var vid = new FakeVideo(); vid.Id = Guid.NewGuid(); vid.Name = "Home video";
    vid.Path = BigFile(Path.Combine(data, "hv.mkv"), 400000);
    var e2 = MakeEnv(item: vid, data: data, cfg: c => c.UseLibrarySelection = false); // legacy mode (explicit), StubOtherVideo=false
    var http = MakeHttpContext(e2.Svc, "/Items/" + vid.Id, "DELETE", userId: e2.User.Id);
    Check("R10 legacy toggle off -> NotApplicable", Evaluate(e2.Svc, http, vid.Id.ToString()).Kind == "NotApplicable");
    var e3 = MakeEnv(item: vid, data: data, cfg: c => { c.UseLibrarySelection = false; c.StubOtherVideo = true; });
    var http3 = MakeHttpContext(e3.Svc, "/Items/" + vid.Id, "DELETE", userId: e3.User.Id);
    Check("R10 toggle on -> Stub", Evaluate(e3.Svc, http3, vid.Id.ToString()).Kind == "Stub");
});
Test("R10b home video full round-trip persists cleanly (Video persist-success path)", () =>
{
    // FakeVideo used to lack the UpdateToRepositoryAsync override the Movie family has,
    // so every persist/badge-image call on a Video "threw" in-harness and the success
    // path had zero positive coverage. With the override the whole cycle must run
    // warning-free: stub -> registry+stub file -> unstub -> awaiting-restoration.
    var warns = new List<string>();
    var data = Path.Combine(tmpRoot, "r10b-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var vid = new FakeVideo(); vid.Id = Guid.NewGuid(); vid.Name = "Home video";
    vid.Path = BigFile(Path.Combine(data, "hv.mkv"), 400000);
    var env = MakeEnv(item: vid, data: data, cfg: c => { c.UseLibrarySelection = false; c.StubOtherVideo = true; },
        svcFactory: (lib, ud, users, reg, sess, _) => new StubService(lib, ud, users, reg, sess, WarnLogger<StubService>(warns)));
    var r = env.Svc.StubItemCore(vid);
    Check("R10b stub ok", r.ok, r.message);
    Check("R10b registry stubbed", EntryState(env.Reg, vid.Path) == "stubbed", EntryState(env.Reg, vid.Path) ?? "null");
    Check("R10b stub file confirmed", StubFormat.Inspect(vid.Path).Kind.ToString() == "Confirmed");
    var (ok2, msg2) = env.Svc.UnstubItem(vid.Id.ToString(), false);
    Check("R10b unstub ok", ok2, msg2);
    Check("R10b awaiting restoration", EntryState(env.Reg, vid.Path) == "awaiting-restoration", EntryState(env.Reg, vid.Path) ?? "null");
    Check("R10b no warnings on the success path", warns.Count == 0, string.Join(" | ", warns));
});
Test("R11 unauthenticated request -> fall through (core 401s)", () =>
{
    var data = Path.Combine(tmpRoot, "r11-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "r11.mkv"), 400000));
    var e2 = MakeEnv(item: item, data: data);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", authed: false);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("R11 NotApplicable", v.Kind == "NotApplicable", v.Kind);
});
Test("R12 unknown user id -> fall through", () =>
{
    var data = Path.Combine(tmpRoot, "r12-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "r12.mkv"), 400000));
    var e2 = MakeEnv(item: item, data: data);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: Guid.NewGuid());
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("R12 NotApplicable", v.Kind == "NotApplicable", v.Kind);
});
Test("MU1 a second user is first-class through the full auth chain", () =>
{
    // The harness used to know exactly ONE user: FindUser(second) missed and every
    // cross-user scenario collapsed into "no user matches". With users+permits wired,
    // user B must pass the whole chain (lookup -> user-scoped item -> CanDelete -> act).
    var data = Path.Combine(tmpRoot, "mu1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "mu1.mkv"), 400000));
    var b = HU.NewUser("second");
    var e2 = MakeEnv(item: item, data: data, users: new[] { b }, permits: (uid, iid) => true);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: b.Id, userName: "second");
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("MU1 verdict Stub for user B", v.Kind == "Stub", v.Kind + " " + v.Message);
    var r = RunFilterDelete(e2.Svc, http, "DELETE");
    Check("MU1 native delete not called", !r.NextCalled);
    Check("MU1 file stubbed under B", StubFormat.Inspect(item.Path).Kind.ToString() == "Confirmed");
    Check("MU1 registry entry", EntryState(e2.Reg, item.Path) == "stubbed", EntryState(e2.Reg, item.Path) ?? "null");
});
Test("MU2 user-scoped visibility boundary: B denied, A control passes", () =>
{
    var data = Path.Combine(tmpRoot, "mu2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "mu2.mkv"), 400000));
    var a = HU.NewUser("alpha"); var b = HU.NewUser("beta");
    var e2 = MakeEnv(item: item, data: data, users: new[] { a, b }, permits: (uid, iid) => uid == a.Id);
    var httpB = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: b.Id, userName: "beta");
    var vB = Evaluate(e2.Svc, httpB, item.Id.ToString());
    Check("MU2 B denied (falls through to core)", vB.Kind == "NotApplicable", vB.Kind + " " + vB.Message);
    Check("MU2 B left file intact", File.Exists(item.Path) && new FileInfo(item.Path).Length > 300000);
    Check("MU2 B left no registry entry", EntryState(e2.Reg, item.Path) == null, EntryState(e2.Reg, item.Path) ?? "null");
    var httpA = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: a.Id, userName: "alpha");
    var vA = Evaluate(e2.Svc, httpA, item.Id.ToString());
    Check("MU2 A control authorized", vA.Kind == "Stub", vA.Kind + " " + vA.Message);
    var r = RunFilterDelete(e2.Svc, httpA, "DELETE");
    Check("MU2 A archives", EntryState(e2.Reg, item.Path) == "stubbed", EntryState(e2.Reg, item.Path) ?? "null");
});
Test("MU3 api-key requests bypass user scoping entirely", () =>
{
    var data = Path.Combine(tmpRoot, "mu3-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "mu3.mkv"), 400000));
    var scoped = false;
    var e2 = MakeEnv(item: item, data: data, permits: (uid, iid) => { scoped = true; return true; });
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", apiKey: true);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("MU3 verdict Stub (api-key)", v.Kind == "Stub", v.Kind + " " + v.Message);
    Check("MU3 user-scoped lookup never consulted", !scoped);
});
Test("MU4 FindUserByName resolves across registered users", () =>
{
    // 13-style principals may carry only the username (no Jellyfin-UserId claim):
    // the name must resolve through the full user registry, not just the first user.
    var data = Path.Combine(tmpRoot, "mu4-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "mu4.mkv"), 400000));
    var b = HU.NewUser("beta");
    var e2 = MakeEnv(item: item, data: data, users: new[] { b }, permits: (uid, iid) => true);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: b.Id, userName: "beta", nameIdOnly: true);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("MU4 username-resolved user authorized", v.Kind == "Stub", v.Kind + " " + v.Message);
});
Test("Q1 multi-season: the season-scoped query sees only its own episodes", () =>
{
    // items: pool mode makes the fake honour AncestorIds via a generic parent-chain walk.
    // s1 fully stubbed, s2 real: s1 must be marked, the series held by ep3, and a query
    // that leaked across seasons (s1 seeing ep3, or the series query missing ep3) fails.
    var data = Path.Combine(tmpRoot, "q1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var series = new FakeSeries { Id = Guid.NewGuid(), Name = "ShowQ1" };
    var s1 = new FakeSeason { Id = Guid.NewGuid(), Name = "S1", ParentId = series.Id, SeriesId = series.Id };
    var s2 = new FakeSeason { Id = Guid.NewGuid(), Name = "S2", ParentId = series.Id, SeriesId = series.Id };
    var ep1 = new FakeEpisode { Id = Guid.NewGuid(), Name = "E1", ParentId = s1.Id, SeriesId = series.Id, IndexNumber = 1, ParentIndexNumber = 1, Path = Path.Combine(data, "E1.mkv") };
    var ep2 = new FakeEpisode { Id = Guid.NewGuid(), Name = "E2", ParentId = s1.Id, SeriesId = series.Id, IndexNumber = 2, ParentIndexNumber = 1, Path = Path.Combine(data, "E2.mkv") };
    var ep3 = new FakeEpisode { Id = Guid.NewGuid(), Name = "E3", ParentId = s2.Id, SeriesId = series.Id, IndexNumber = 1, ParentIndexNumber = 2, Path = Path.Combine(data, "E3.mkv") };
    WriteStub(ep1.Path, "o1"); WriteStub(ep2.Path, "o2"); BigFile(ep3.Path, 1000);
    var reg = new StubRegistry(data);
    reg.Put(new StubEntry { ItemId = ep1.Id.ToString(), Title = "E1", Path = ep1.Path, State = "stubbed", OpId = "o1", Kind = "episode", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Put(new StubEntry { ItemId = ep2.Id.ToString(), Title = "E2", Path = ep2.Path, State = "stubbed", OpId = "o2", Kind = "episode", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var e2 = MakeEnv(item: null, items: new BaseItem[] { series, s1, s2, ep1, ep2, ep3 }, data: data, reg: reg);
    Check("Q1 s1 fully archived -> marked", s1.Name.EndsWith(" [Archived]"), s1.Name);
    Check("Q1 series held by real ep3 -> unmarked", !series.Name.Contains("[Archived]"), series.Name);
    Check("Q1 s2 untouched", !s2.Name.Contains("[Archived]"), s2.Name);
});
Test("Q2 episode directly under the series (no season) still counts in the series query", () =>
{
    var data = Path.Combine(tmpRoot, "q2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var series = new FakeSeries { Id = Guid.NewGuid(), Name = "ShowQ2" };
    var ep = new FakeEpisode { Id = Guid.NewGuid(), Name = "E1", ParentId = series.Id, SeriesId = Guid.Empty, IndexNumber = 1, ParentIndexNumber = 1, Path = Path.Combine(data, "E1.mkv") };
    WriteStub(ep.Path, "o1");
    var reg = new StubRegistry(data);
    reg.Put(new StubEntry { ItemId = ep.Id.ToString(), Title = "E1", Path = ep.Path, State = "stubbed", OpId = "o1", Kind = "episode", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    MakeEnv(item: null, items: new BaseItem[] { series, ep }, data: data, reg: reg);
    Check("Q2 seasonless episode marks the series", series.Name.EndsWith(" [Archived]"), series.Name);
});
Test("Q3 a container query never leaks a sibling container's episodes", () =>
{
    var data = Path.Combine(tmpRoot, "q3-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var sa = new FakeSeries { Id = Guid.NewGuid(), Name = "ShowQA" };
    var sb = new FakeSeries { Id = Guid.NewGuid(), Name = "ShowQB" };
    var sea = new FakeSeason { Id = Guid.NewGuid(), Name = "SA", ParentId = sa.Id, SeriesId = sa.Id };
    var seb = new FakeSeason { Id = Guid.NewGuid(), Name = "SB", ParentId = sb.Id, SeriesId = sb.Id };
    var epa = new FakeEpisode { Id = Guid.NewGuid(), Name = "EA", ParentId = sea.Id, SeriesId = sa.Id, IndexNumber = 1, ParentIndexNumber = 1, Path = Path.Combine(data, "EA.mkv") };
    var epb = new FakeEpisode { Id = Guid.NewGuid(), Name = "EB", ParentId = seb.Id, SeriesId = sb.Id, IndexNumber = 1, ParentIndexNumber = 1, Path = Path.Combine(data, "EB.mkv") };
    WriteStub(epa.Path, "oa"); BigFile(epb.Path, 1000);
    var reg = new StubRegistry(data);
    reg.Put(new StubEntry { ItemId = epa.Id.ToString(), Title = "EA", Path = epa.Path, State = "stubbed", OpId = "oa", Kind = "episode", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    MakeEnv(item: null, items: new BaseItem[] { sa, sb, sea, seb, epa, epb }, data: data, reg: reg);
    Check("Q3 fully archived series marked", sa.Name.EndsWith(" [Archived]"), sa.Name);
    Check("Q3 sibling series with real media unmarked", !sb.Name.Contains("[Archived]"), sb.Name);
});

// ================= scope, authorization & restoration =================
Test("D1a empty selection covers every library", () =>
{
    var data = Path.Combine(tmpRoot, "d1a-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "d1a.mkv"), 400000));
    var e2 = MakeEnv(item: item, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = ""; });
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    Check("D1a filter: covered -> Stub", Evaluate(e2.Svc, http, item.Id.ToString()).Kind == "Stub");
    var r = e2.Svc.StubItemCore(item);
    Check("D1a core archives", r.ok, r.message);
});
Test("D1b A1: typo'd library id lists fail CLOSED (never cover-everything, never silently lost)", () =>
{
    var data = Path.Combine(tmpRoot, "d1b-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "d1b.mkv"), 400000));
    var libId = Guid.NewGuid();
    var vf = new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = libId.ToString(), Locations = new[] { data } };
    Func<MethodInfo, object[], object> ov = (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return new List<MediaBrowser.Model.Entities.VirtualFolderInfo> { vf };
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && g == item.Id ? item : null;
        return null;
    };
    // baseline: with a VALID list the item IS covered - otherwise the pins below prove nothing
    var e0 = MakeEnv(item: item, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = libId.ToString(); }, libOverride: ov);
    Check("D1b baseline valid allow-list -> Stub", Evaluate(e0.Svc, MakeHttpContext(e0.Svc, "/Items/" + item.Id, "DELETE", userId: e0.User.Id), item.Id.ToString()).Kind == "Stub");
    // typo'd allow-list: must NOT read as "cover everything" (the empty-list default)
    var e2 = MakeEnv(item: item, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = "not-a-guid, 42, ,x"; }, libOverride: ov);
    var v = Evaluate(e2.Svc, MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id), item.Id.ToString());
    Check("D1b A1 typo'd allow-list -> Indeterminate (delete refused, never cover-everything)", v.Kind == "Indeterminate", v.Kind);
    Check("D1b A1 file intact", File.Exists(item.Path));
    var r = e2.Svc.StubItemCore(item);
    Check("D1b A1 core refuses with scope-unresolved wording", !r.ok && r.message.Contains("Cannot verify library scope"), r.message);
    // typo'd EXCLUSION: must not vanish silently either (a typo'd exclusion used to mean "no exclusion")
    var e3 = MakeEnv(item: item, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = libId.ToString(); c.ExcludedLibraryIds = "oops"; }, libOverride: ov);
    Check("D1b A1 typo'd exclusion -> Indeterminate (exclusion never silently lost)", Evaluate(e3.Svc, MakeHttpContext(e3.Svc, "/Items/" + item.Id, "DELETE", userId: e3.User.Id), item.Id.ToString()).Kind == "Indeterminate");
    // one bad token among valid GUIDs: the WHOLE list fails closed - no partial drop
    var e4 = MakeEnv(item: item, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = libId + ",42"; }, libOverride: ov);
    Check("D1b A1 valid GUID + typo -> still fails closed (no partial drop)", Evaluate(e4.Svc, MakeHttpContext(e4.Svc, "/Items/" + item.Id, "DELETE", userId: e4.User.Id), item.Id.ToString()).Kind == "Indeterminate");
    // empty lists keep the fresh-default "cover every library" semantics (D1a pins that); a typo is not emptiness
});
Test("D1c unresolved scope REFUSES the delete (failed resolution != out-of-scope)", () =>
{
    var data = Path.Combine(tmpRoot, "d1c-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var libId = Guid.NewGuid().ToString();
    var item = MovieFile(BigFile(Path.Combine(data, "d1c.mkv"), 400000));
    var e2 = MakeEnv(item: item, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = libId; },
        libOverride: (m, a) => m.Name == "GetItemById" && a.Length > 0 && a[0] is Guid g && g == item.Id ? item : null);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("D1c delete refused (Indeterminate, never native delete)", v.Kind == "Indeterminate", v.Kind);
    Check("D1c file intact", File.Exists(item.Path));
    var r = e2.Svc.StubItemCore(item);
    Check("D1c core refuses with scope-unresolved wording", !r.ok && r.message.Contains("Cannot verify library scope"), r.message);
    var hBulk = MakeHttpContext(e2.Svc, "/Items", "DELETE", queryIds: item.Id.ToString(), userId: e2.User.Id);
    Check("D1c unresolved blocks the bulk too", BulkBlocked(e2.Svc, hBulk).Count == 1);
});
Test("D1d multi-root libraries: every physical root counts", () =>
{
    var data = Path.Combine(tmpRoot, "d1d-" + Guid.NewGuid().ToString("N"));
    var libA = Path.Combine(data, "RootA"); var libC = Path.Combine(data, "RootC"); var libOut = Path.Combine(data, "Outside");
    Directory.CreateDirectory(libA); Directory.CreateDirectory(libC); Directory.CreateDirectory(libOut);
    var libId = Guid.NewGuid();
    var vf = new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = libId.ToString(), Locations = new[] { libA, libC } };
    Func<MediaBrowser.Controller.Entities.BaseItem, Func<MethodInfo, object[], object>> makeOv = it => (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return new List<MediaBrowser.Model.Entities.VirtualFolderInfo> { vf };
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && g == it.Id ? it : null;
        return null;
    };
    var cfgL = (Action<PluginConfiguration>)(c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = libId.ToString(); });
    var inC = MovieFile(BigFile(Path.Combine(libC, "c.mkv"), 400000));
    var e2 = MakeEnv(item: inC, data: data, cfg: cfgL, libOverride: makeOv(inC));
    var h2 = MakeHttpContext(e2.Svc, "/Items/" + inC.Id, "DELETE", userId: e2.User.Id);
    Check("D1d file under the SECOND root -> Stub", Evaluate(e2.Svc, h2, inC.Id.ToString()).Kind == "Stub");
    var outX = MovieFile(BigFile(Path.Combine(libOut, "x.mkv"), 400000));
    var e3 = MakeEnv(item: outX, data: data, cfg: cfgL, libOverride: makeOv(outX));
    var h3 = MakeHttpContext(e3.Svc, "/Items/" + outX.Id, "DELETE", userId: e3.User.Id);
    Check("D1d file outside all roots -> NotApplicable", Evaluate(e3.Svc, h3, outX.Id.ToString()).Kind == "NotApplicable");
});
Test("D1e Windows path case handling (root match is case-insensitive)", () =>
{
    if (!OperatingSystem.IsWindows()) { Check("D1e skipped (non-Windows)", true); return; }
    var data = Path.Combine(tmpRoot, "d1e-" + Guid.NewGuid().ToString("N"));
    var root = Path.Combine(data, "MoviesLib");
    Directory.CreateDirectory(root);
    var odd = Path.Combine(data, "movieslib", "SUB"); // deliberately different case
    var item = MovieFile(BigFile(Path.Combine(odd, "v.mkv"), 400000));
    var folder = new Folder(); folder.Path = root;
    var libId = Guid.NewGuid().ToString();
    var e2 = MakeEnv(item: item, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = libId; },
        libOverride: (m, a) => m.Name == "GetItemById"
            ? (a.Length > 0 && a[0] is Guid g && g.ToString() == libId ? folder : (a.Length > 0 && a[0] is Guid g2 && g2 == item.Id ? item : null))
            : null);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    Check("D1e case-different path still in scope -> Stub", Evaluate(e2.Svc, http, item.Id.ToString()).Kind == "Stub");
});
Test("D1i 8.3 short-form library root matches long-form item paths (Windows)", () =>
{
    if (!OperatingSystem.IsWindows()) { Check("D1i skipped (non-Windows)", true); return; }
    var data = Path.Combine(tmpRoot, "d1i-" + Guid.NewGuid().ToString("N"));
    var root = Path.Combine(data, "My Movies Lib");
    Directory.CreateDirectory(root);
    var sb = new System.Text.StringBuilder(Math.Max(512, root.Length + 2));
    uint slen = WinPaths.GetShortPathName(root, sb, (uint)sb.Capacity);
    var shortRoot = slen == 0 || slen >= sb.Capacity ? "" : sb.ToString(0, (int)slen);
    if (shortRoot.Length == 0 || string.Equals(shortRoot, root, StringComparison.OrdinalIgnoreCase))
    { Check("D1i skipped (8.3 names unavailable on this volume)", true); return; }
    var item = MovieFile(BigFile(Path.Combine(root, "v.mkv"), 400000));
    var folder = new Folder(); folder.Path = shortRoot; // library configured in SHORT form
    var libId = Guid.NewGuid().ToString();
    var e2 = MakeEnv(item: item, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = libId; },
        libOverride: (m, a) => m.Name == "GetItemById"
            ? (a.Length > 0 && a[0] is Guid g && g.ToString() == libId ? folder : (a.Length > 0 && a[0] is Guid g2 && g2 == item.Id ? item : null))
            : null);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    Check("D1i short-form root vs long-form path -> in scope (Stub)", Evaluate(e2.Svc, http, item.Id.ToString()).Kind == "Stub");
    e2.Svc.Cfg.ExcludedPaths = shortRoot; // exclusion spelled short must still win
    var http2 = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    Check("D1i short-form exclusion wins -> NotApplicable", Evaluate(e2.Svc, http2, item.Id.ToString()).Kind == "NotApplicable");
});
Test("D1f no permanent root cache: settings and library-location changes take effect immediately", () =>
{
    var data = Path.Combine(tmpRoot, "d1f-" + Guid.NewGuid().ToString("N"));
    var libA = Path.Combine(data, "LibA"); var libB = Path.Combine(data, "LibB"); var extra = Path.Combine(data, "Extra");
    Directory.CreateDirectory(libA); Directory.CreateDirectory(libB); Directory.CreateDirectory(extra);
    var idA = Guid.NewGuid().ToString(); var idB = Guid.NewGuid().ToString();
    var locsA = new List<string> { libA }; // mutable: simulates a library gaining a location
    var folderA = new Folder(); folderA.Path = libA;
    var folderB = new Folder(); folderB.Path = libB;
    var item = MovieFile(BigFile(Path.Combine(extra, "x.mkv"), 400000)); // lives under 'extra', NOT yet in any root
    var e2 = MakeEnv(item: item, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = idA; },
        libOverride: (m, a) =>
        {
            if (m.Name == "GetVirtualFolders") return new List<MediaBrowser.Model.Entities.VirtualFolderInfo>
            {
                new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = idA, Locations = locsA.ToArray() },
                new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = idB, Locations = new[] { libB } }
            };
            if (m.Name == "GetItemById" && a.Length > 0 && a[0] is Guid g)
            {
                if (g.ToString() == idA) return folderA;
                if (g.ToString() == idB) return folderB;
                if (g == item.Id) return item;
            }
            return null;
        });
    var http = () => MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    Check("D1f item outside selected roots -> NotApplicable", Evaluate(e2.Svc, http(), item.Id.ToString()).Kind == "NotApplicable");
    // runtime LIBRARY LOCATION change: LibA gains the 'extra' folder -> same item now in scope
    locsA.Add(extra);
    Check("D1f location change detected (no stale cache) -> Stub", Evaluate(e2.Svc, http(), item.Id.ToString()).Kind == "Stub");
    // runtime SETTINGS change: selection switches to LibB -> item positively outside -> fall through
    e2.Svc.Cfg.EnabledLibraryIds = idB;
    Check("D1f selection change detected -> NotApplicable", Evaluate(e2.Svc, http(), item.Id.ToString()).Kind == "NotApplicable");
});
Test("D1g library resolution throwing refuses deletion (and blocks the bulk)", () =>
{
    var data = Path.Combine(tmpRoot, "d1g-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var libId = Guid.NewGuid().ToString();
    var item = MovieFile(BigFile(Path.Combine(data, "d1g.mkv"), 400000));
    var e2 = MakeEnv(item: item, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = libId; },
        libOverride: (m, a) =>
        {
            if (m.Name == "GetVirtualFolders") throw new InvalidOperationException("library db down");
            if (m.Name == "GetItemById" && a.Length > 0 && a[0] is Guid g && g == item.Id) return item;
            return null;
        });
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("D1g delete refused (Indeterminate)", v.Kind == "Indeterminate", v.Kind);
    Check("D1g file intact", File.Exists(item.Path));
    var hBulk = MakeHttpContext(e2.Svc, "/Items", "DELETE", queryIds: item.Id.ToString(), userId: e2.User.Id);
    Check("D1g bulk blocked", BulkBlocked(e2.Svc, hBulk).Count == 1);
    var r = e2.Svc.StubItemCore(item);
    Check("D1g core refuses", !r.ok && r.message.Contains("Cannot verify library scope"), r.message);
    // Non-archivable kind (audio): the plugin would NEVER archive it - it has no stake in
    // library coverage, so it rides native even when scope is Unresolved (same order as
    // the bulk gate InArchiveScope, which checks the kind first).
    var audio = new FakeAudio(); audio.Id = Guid.NewGuid(); audio.Name = "Song";
    var aData = Path.Combine(tmpRoot, "d1g-audio-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(aData);
    audio.Path = Path.Combine(aData, "song.mp3"); File.WriteAllBytes(audio.Path, new byte[64]);
    var envA = MakeEnv(data: aData, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") throw new InvalidOperationException("library db down");
        if (m.Name == "GetItemById" && a.Length > 0 && a[0] is Guid g && g == audio.Id) return audio;
        return null;
    });
    var hAudio = MakeHttpContext(envA.Svc, "/Items/" + audio.Id, "DELETE", userId: envA.User.Id);
    var vA = Evaluate(envA.Svc, hAudio, audio.Id.ToString());
    Check("D1g non-archivable kind rides native even when scope unresolved", vA.Kind == "NotApplicable", vA.Kind);
    Check("D1g non-archivable bulk not blocked", BulkBlocked(envA.Svc, MakeHttpContext(envA.Svc, "/Items", "DELETE", queryIds: audio.Id.ToString(), userId: envA.User.Id)).Count == 0);
    Check("D1g audio file untouched", File.Exists(audio.Path));
});
Test("D1h bulk container: InScope AND Unresolved are batch-handled (never native); confirmed OutOfScope falls through", () =>
{
    var data = Path.Combine(tmpRoot, "d1h-" + Guid.NewGuid().ToString("N"));
    var libA = Path.Combine(data, "LibA"); Directory.CreateDirectory(libA);
    var idA = Guid.NewGuid().ToString(); var idB = Guid.NewGuid().ToString();
    var folderA = new Folder(); folderA.Path = libA;
    var show = new FakeSeries(); show.Id = Guid.NewGuid(); show.Name = "Show"; show.Path = Path.Combine(libA, "Show");
    // unresolved: selection configured, library does not resolve -> container MUST block the bulk
    var eU = MakeEnv(item: show, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = idA; },
        libOverride: (m, a) => m.Name == "GetItemById" && a.Length > 0 && a[0] is Guid g && g == show.Id ? show : null);
    var hU = MakeHttpContext(eU.Svc, "/Items", "DELETE", queryIds: show.Id.ToString(), userId: eU.User.Id);
    Check("D1h unresolved container blocks bulk", BulkBlocked(eU.Svc, hU).Count == 1);
    // in scope: selection resolves to LibA, series sits inside -> blocks
    var eIn = MakeEnv(item: show, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = idA; },
        libOverride: (m, a) => m.Name == "GetItemById" && a.Length > 0 && a[0] is Guid g
            ? (g.ToString() == idA ? folderA : (g == show.Id ? show : null)) : null);
    var hIn = MakeHttpContext(eIn.Svc, "/Items", "DELETE", queryIds: show.Id.ToString(), userId: eIn.User.Id);
    Check("D1h in-scope container blocks bulk", BulkBlocked(eIn.Svc, hIn).Count == 1);
    // confirmed out-of-scope: selection resolves to LibB only -> falls through (core deletes natively)
    var eOut = MakeEnv(item: show, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = idB; },
        libOverride: (m, a) => m.Name == "GetItemById" && a.Length > 0 && a[0] is Guid g
            ? (g.ToString() == idB ? new Folder { Path = Path.Combine(data, "LibB") } : (g == show.Id ? show : null)) : null);
    var hOut = MakeHttpContext(eOut.Svc, "/Items", "DELETE", queryIds: show.Id.ToString(), userId: eOut.User.Id);
    Check("D1h out-of-scope container not blocked", BulkBlocked(eOut.Svc, hOut).Count == 0);
});
Test("D1i library names are irrelevant: any library (Anime, Dragon Ball, whatever) archives", () =>
{
    var data = Path.Combine(tmpRoot, "d1i-" + Guid.NewGuid().ToString("N"));
    var animeDir = Path.Combine(data, "Anime"); var dbDir = Path.Combine(data, "DBZ");
    Directory.CreateDirectory(animeDir); Directory.CreateDirectory(dbDir);
    var idA = Guid.NewGuid().ToString(); var idB = Guid.NewGuid().ToString();
    Func<MediaBrowser.Controller.Entities.BaseItem, string, string, Func<MethodInfo, object[], object>> ov = (it, lid, lpath) => (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return new List<MediaBrowser.Model.Entities.VirtualFolderInfo>
        { new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = lid, Name = "ignored-on-purpose", Locations = new[] { lpath } } };
        if (m.Name == "GetItemList") return new List<BaseItem> { it };
        if (m.Name == "GetItemById" && a.Length > 0 && a[0] is Guid g && g == it.Id) return it;
        return null;
    };
    var ep = new FakeEpisode(); ep.Id = Guid.NewGuid(); ep.Name = "EP 1"; ep.Path = BigFile(Path.Combine(animeDir, "e1.mkv"), 400000);
    var e1 = MakeEnv(item: ep, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = idA; }, libOverride: ov(ep, idA, animeDir));
    var h1 = MakeHttpContext(e1.Svc, "/Items/" + ep.Id, "DELETE", userId: e1.User.Id);
    Check("D1i episode under any-named library -> Stub", Evaluate(e1.Svc, h1, ep.Id.ToString()).Kind == "Stub");
    var mv = MovieFile(BigFile(Path.Combine(dbDir, "movie.mkv"), 400000));
    var e2 = MakeEnv(item: mv, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = idB; }, libOverride: ov(mv, idB, dbDir));
    var h2 = MakeHttpContext(e2.Svc, "/Items/" + mv.Id, "DELETE", userId: e2.User.Id);
    Check("D1i movie under any-named library -> Stub", Evaluate(e2.Svc, h2, mv.Id.ToString()).Kind == "Stub");
});
Test("D2 library + watched policy enforced in the shared core (every entry point)", () =>
{
    var data = Path.Combine(tmpRoot, "d2-" + Guid.NewGuid().ToString("N"));
    var libA = Path.Combine(data, "A"); var libB = Path.Combine(data, "B");
    Directory.CreateDirectory(libA); Directory.CreateDirectory(libB);
    var folder = new Folder(); folder.Path = libA;
    var libId = Guid.NewGuid().ToString();
    var item = MovieFile(BigFile(Path.Combine(libB, "b.mkv"), 400000));
    var e2 = MakeEnv(item: item, data: data, cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = libId; },
        libOverride: (m, a) => m.Name == "GetItemList" ? new List<BaseItem> { item }
            : m.Name == "GetItemById"
                ? (a.Length > 0 && a[0] is Guid g && g.ToString() == libId ? folder : (a.Length > 0 && a[0] is Guid g2 && g2 == item.Id ? item : null))
                : null);
    var r1 = e2.Svc.StubItemCore(item);
    Check("D2 StubItemCore refuses out-of-scope", !r1.ok && r1.message.Contains("scope policy"), r1.message);
    var r2 = e2.Svc.StubItemCoreForUser(item, Initiator.FromUser("someone"));
    Check("D2 ForUser refuses out-of-scope", !r2.ok && r2.message.Contains("scope policy"), r2.message);
    var r3 = e2.Svc.StubItem(item.Id.ToString());
    Check("D2 admin endpoint refuses out-of-scope", !r3.ok && r3.message.Contains("scope policy"), r3.message);
    Check("D2 file intact", File.Exists(item.Path));
    var wItem = MovieFile(BigFile(Path.Combine(data, "w.mkv"), 400000));
    var e3 = MakeEnv(watched: false, item: wItem, data: Path.Combine(tmpRoot, "d2w-" + Guid.NewGuid().ToString("N")), cfg: c => c.RequireWatched = true); // explicit pin
    var r4 = e3.Svc.StubItemCore(wItem);
    Check("D2 core also enforces the watched policy", !r4.ok && r4.message.Contains("Not watched"), r4.message);
});
Test("D3a user-lookup failure refuses the delete (never falls through to native delete)", () =>
{
    var data = Path.Combine(tmpRoot, "d3a-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "d3a.mkv"), 400000));
    var e2 = MakeEnv(item: item, data: data, userOverride: (m, a) => throw new InvalidOperationException("user db down"));
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("D3a Indeterminate (refused, 500)", v.Kind == "Indeterminate", v.Kind);
    Check("D3a file intact", File.Exists(item.Path));
});
Test("D3b CanDelete exception refuses the delete (probe failure != denial)", () =>
{
    var data = Path.Combine(tmpRoot, "d3b-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "d3b.mkv"), 400000));
    item.CanDeleteThrows = true;
    var e2 = MakeEnv(item: item, data: data);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("D3b Indeterminate", v.Kind == "Indeterminate", v.Kind);
    Check("D3b file intact", File.Exists(item.Path));
});
Test("D3c API-key caller: user manager never consulted (claim/scheme detection)", () =>
{
    var data = Path.Combine(tmpRoot, "d3c-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "d3c.mkv"), 400000));
    var apiUser = Helpers.NewUser("apikey-session");
    var e2 = MakeEnv(item: item, data: data, userOverride: (m, a) =>
        m.Name == "GetUserById" ? throw new InvalidOperationException("must not be called for api-key")
        : m.Name == "GetUsers" ? new List<User> { apiUser } : null);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", apiKey: true);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("D3c Stub without any user lookup", v.Kind == "Stub", v.Kind);
});
Test("D4 identity guard: length + head bytes (narrows the race window, does not close it)", () =>
{
    var mi = typeof(StubService).GetMethod("FileIdentityUnchanged", BindingFlags.NonPublic | BindingFlags.Static);
    var pth = BigFile(Path.Combine(tmpRoot, "d4-" + Guid.NewGuid().ToString("N"), "f.bin"), 100000);
    var head = new byte[64]; Array.Copy(File.ReadAllBytes(pth), head, 64);
    Check("D4 unchanged -> true", (bool)mi.Invoke(null, new object[] { pth, 100000L, head }));
    var diff = new byte[100000]; for (var i = 0; i < diff.Length; i++) diff[i] = 0xFF;
    File.WriteAllBytes(pth, diff);
    Check("D4 head changed (same size) -> false", !(bool)mi.Invoke(null, new object[] { pth, 100000L, head }));
    File.WriteAllBytes(pth, new byte[50000]);
    Check("D4 size changed -> false", !(bool)mi.Invoke(null, new object[] { pth, 100000L, head }));
    File.Delete(pth);
    Check("D4 vanished -> false", !(bool)mi.Invoke(null, new object[] { pth, 100000L, head }));
});
Test("D5a purge/unstub refuse a placeholder with a foreign op-id (shared verified removal)", () =>
{
    var data = Path.Combine(tmpRoot, "d5a-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "d5a.mkv");
    WriteStub(pth, "foreign-op");
    var item = MovieFile(pth);
    var e2 = MakeEnv(item: item, data: data);
    PutEntry(e2.Reg, item.Id.ToString(), pth, "stubbed", "my-op");
    var (ok1, m1) = e2.Svc.PurgeItem(item.Id.ToString());
    Check("D5a purge refuses", !ok1 && m1.Contains("does not match"), m1);
    Check("D5a file intact", File.Exists(pth));
    var (ok2, m2) = e2.Svc.UnstubItem(item.Id.ToString(), false);
    Check("D5a unstub refuses too", !ok2 && m2.Contains("does not match"), m2);
    Check("D5a state unchanged", EntryState(e2.Reg, pth) == "stubbed");
});
Test("D5b registry save failure after placeholder removal is reported honestly", () =>
{
    var data = Path.Combine(tmpRoot, "d5b-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "d5b.mkv");
    WriteStub(pth, "opB5");
    var item = MovieFile(pth);
    // Linux has no mandatory locks - use the seam registry there (FailFrom=2: the
    // commit save fails, mirroring the locked-file behaviour below).
    var e2 = MakeEnv(item: item, data: data, reg: OperatingSystem.IsWindows() ? null : new FailAfterSave(data) { FailFrom = 2 });
    PutEntry(e2.Reg, item.Id.ToString(), pth, "stubbed", "opB5");
    if (OperatingSystem.IsWindows())
    {
        // Windows: a real exclusive lock makes the registry write fail for real.
        var regPath = Path.Combine(data, "registry.json");
        using (var lockFs = new FileStream(regPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var (ok, msg) = e2.Svc.UnstubItem(item.Id.ToString(), false);
            Check("D5b honest failure reported", !ok && msg.Contains("registry save failed"), msg);
        }
    }
    else
    {
        // POSIX has no mandatory file locks: fail the save itself through the seam
        // (same contract: the placeholder is gone, the registry write honestly fails).
        var (ok, msg) = e2.Svc.UnstubItem(item.Id.ToString(), false);
        Check("D5b honest failure reported", !ok && msg.Contains("registry save failed"), msg);
    }
    Check("D5b placeholder was removed (state changed, registry not persisted)", !File.Exists(pth));
});
Test("D6 restoration semantics: awaiting state, reconcile, honest re-request", () =>
{
    var data = Path.Combine(tmpRoot, "d6-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "d6.mkv");
    WriteStub(pth, "opD6");
    var item = MovieFile(pth);
    var e2 = MakeEnv(item: item, data: data);
    PutEntry(e2.Reg, item.Id.ToString(), pth, "stubbed", "opD6");
    var (okU, msgU) = e2.Svc.UnstubItem(item.Id.ToString(), false);
    Check("D6a unstub ok + awaiting wording", okU && msgU.Contains("awaits"), msgU);
    Check("D6a state awaiting-restoration", EntryState(e2.Reg, pth) == "awaiting-restoration", EntryState(e2.Reg, pth) ?? "null");
    File.WriteAllBytes(pth, new byte[300000]); // real file dropped back
    _ = MakeEnv(data: data, reg: e2.Reg).Svc; // constructor runs Reconcile
    Check("D6b reconcile completes restoration", EntryState(e2.Reg, pth) == "restored", EntryState(e2.Reg, pth) ?? "null");

    var dataC = Path.Combine(tmpRoot, "d6c-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dataC);
    var regC = new StubRegistry(dataC);
    var epId = Guid.NewGuid().ToString();
    regC.Put(new StubEntry { ItemId = epId, Title = "E1", Path = Path.Combine(dataC, "e1.mkv"), State = "deleted", OpId = "opx", Kind = "episode", StubbedAt = DateTime.UtcNow.AddHours(-2).ToString("o"), DeletedAt = DateTime.UtcNow.AddHours(-1).ToString("o") });
    regC.Save();
    var eC = MakeEnv(data: dataC, reg: regC);
    var (okC, msgC) = eC.Svc.Reacquire(epId);
    Check("D6c episode: no provider, honest refusal", !okC && msgC.Contains("No restoration provider"), msgC);
    Check("D6c state unchanged", regC.FindByItem(epId).State == "deleted");

    var dataD = Path.Combine(tmpRoot, "d6d-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dataD);
    var regD = new StubRegistry(dataD);
    var mId = Guid.NewGuid().ToString();
    regD.Put(new StubEntry { ItemId = mId, Title = "M", Path = Path.Combine(dataD, "m.mkv"), State = "deleted", OpId = "opy", Kind = "movie", StubbedAt = DateTime.UtcNow.AddHours(-2).ToString("o"), DeletedAt = DateTime.UtcNow.AddHours(-1).ToString("o") });
    regD.Save();
    var eD = MakeEnv(data: dataD, reg: regD);
    var (okD, msgD) = eD.Svc.Reacquire(mId);
    Check("D6d no provider configured -> refusal", !okD && msgD.Contains("No restoration provider configured"), msgD);
    Check("D6d state unchanged (never a false success)", regD.FindByItem(mId).State == "deleted");

    var dataE = Path.Combine(tmpRoot, "d6e-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dataE);
    var regE = new StubRegistry(dataE);
    var mId2 = Guid.NewGuid().ToString();
    regE.Put(new StubEntry { ItemId = mId2, Title = "M2", Path = Path.Combine(dataE, "m2.mkv"), State = "deleted", OpId = "opz", Kind = "movie", RadarrMovieId = 4242, StubbedAt = DateTime.UtcNow.AddHours(-2).ToString("o"), DeletedAt = DateTime.UtcNow.AddHours(-1).ToString("o") });
    regE.Save();
    var eE = MakeEnv(data: dataE, reg: regE, cfg: c => { c.RadarrUrl = "http://127.0.0.1:9/"; c.RadarrApiKey = "test"; });
    var (okE, msgE) = eE.Svc.Reacquire(mId2);
    Check("D6e unreachable provider -> NOT accepted", !okE && msgE.Contains("NOT accepted"), msgE);
    Check("D6e state unchanged", regE.FindByItem(mId2).State == "deleted");
});

// ================= maintenance, acquisition providers, markers =================
System.Net.Http.HttpResponseMessage ArrOk(string json) =>
    new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json") };

(Env env, List<string> Calls, FakeEpisode Ep) SonarrEnv(bool shared, Action<PluginConfiguration> extra = null, bool seasonFolder = false, string seriesPath = null)
{
    var data = Path.Combine(tmpRoot, "sv12-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var ep = new FakeEpisode(); ep.Id = Guid.NewGuid(); ep.Name = "EP2"; ep.ParentIndexNumber = 1; ep.IndexNumber = 2;
    // standard Sonarr layout keeps season files in <series>\Season N\; flat layouts in <series>\
    var fileDir = seasonFolder ? Path.Combine(showDir, "Season 1") : showDir;
    Directory.CreateDirectory(fileDir);
    ep.Path = BigFile(Path.Combine(fileDir, "S01E02.mkv"), 400000);
    var calls = new List<string>();
    var env = MakeEnv(item: ep, data: data, cfg: c => { c.StubEpisodes = true; c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; extra?.Invoke(c); });
    // Live Sonarr contract: episodeFileId is a
    // SINGULAR int (0 = no file); there is no episodeFileIds array.
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        var b = req.Content == null ? "" : req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        calls.Add(m + " " + q + " " + b);
        if (m == "GET" && q == "/api/v3/series")
        {
            var sp = (seriesPath ?? showDir).Replace('\\', '/');
            return ArrOk("[{\"id\":3,\"path\":\"" + sp + "\"}]");
        }
        if (m == "GET" && q.StartsWith("/api/v3/episode?"))
            return shared
                ? ArrOk("[{\"id\":11,\"seasonNumber\":1,\"episodeNumber\":2,\"episodeFileId\":21},{\"id\":12,\"seasonNumber\":1,\"episodeNumber\":3,\"episodeFileId\":21}]")
                : ArrOk("[{\"id\":11,\"seasonNumber\":1,\"episodeNumber\":2,\"episodeFileId\":21},{\"id\":12,\"seasonNumber\":1,\"episodeNumber\":3,\"episodeFileId\":22}]");
        if (m == "GET" && q.StartsWith("/api/v3/episodefile/21")) return ArrOk("{\"id\":21,\"path\":\"" + ep.Path.Replace('\\', '/') + "\"}");
        if (m == "GET" && q.StartsWith("/api/v3/episode/11")) return ArrOk("{\"id\":11,\"title\":\"EP2\",\"monitored\":true,\"seasonNumber\":1}");
        if (m == "PUT") return ArrOk("{\"id\":11}");
        return ArrOk("[]");
    };
    return (env, calls, ep);
}

Test("J1 corrupted journal is quarantined, never silently treated as empty", () =>
{
    var data = Path.Combine(tmpRoot, "j1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var jf = Path.Combine(data, "journal.json");
    File.WriteAllText(jf, "[{\"OpId\":\"opX\", broken json");
    var entries = StubJournal.Load(data, out var corrupted);
    Check("J1 corrupted flagged", corrupted);
    Check("J1 entries empty (quarantined)", entries.Count == 0);
    Check("J1 quarantined copy kept", Directory.GetFiles(data, "journal.json.corrupt-*").Length == 1);
    Check("J1 quarantine kept original bytes", File.ReadAllText(Directory.GetFiles(data, "journal.json.corrupt-*")[0]).StartsWith("[{\"OpId\":\"opX\""));
    Check("J1 active journal gone", !File.Exists(jf));
});
Test("J2 corrupt journal refuses archive until an operator restores it (file untouched)", () =>
{
    var data = Path.Combine(tmpRoot, "j2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    File.WriteAllText(Path.Combine(data, "journal.json"), "not json at all");
    var pth = BigFile(Path.Combine(data, "v.mkv"), 400000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data);
    var r = env.Svc.StubItemCore(item);
    Check("J2 refused with journal wording", !r.ok && r.message.Contains("Journal is corrupted"), r.message);
    Check("J2 file untouched", File.Exists(pth) && new FileInfo(pth).Length == 400000);
    Check("J2 refusal wrote no fresh journal", !File.Exists(Path.Combine(data, "journal.json")));
});
Test("R13 Radarr monitor PUT is the FULL movie object (no field wipe)", () =>
{
    var data = Path.Combine(tmpRoot, "r13-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var calls = new List<string>();
    var env = MakeEnv(item: item, data: data, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        var b = req.Content == null ? "" : req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        calls.Add(m + " " + q + " " + b);
        if (m == "GET" && q == "/api/v3/movie") return ArrOk("[{\"id\":7,\"title\":\"Kept\",\"monitored\":true,\"movieFile\":{\"path\":\"" + pth.Replace('\\', '/') + "\"}}]");
        if (m == "GET" && q.StartsWith("/api/v3/movie/7")) return ArrOk("{\"id\":7,\"title\":\"Kept\",\"tmdbId\":123,\"monitored\":true,\"folder\":\"" + Path.Combine(data, "T").Replace('\\', '/') + "\"}");
        if (m == "PUT") return ArrOk("{\"id\":7}");
        return ArrOk("[]");
    };
    var r = env.Svc.StubItemCore(item);
    Check("R13 stubbed", r.ok, r.message);
    var put = calls.FirstOrDefault(c => c.StartsWith("PUT"));
    Check("R13 PUT keeps other fields + flips monitored", put != null && put.Contains("\"title\":\"Kept\"") && put.Contains("\"tmdbId\":123") && put.Contains("\"monitored\":false"), put);
});
Test("R14/R15 re-request search is targeted with movieIds (and only when configured)", () =>
{
    Func<bool, (List<string>, bool)> run = trigger =>
    {
        var data = Path.Combine(tmpRoot, "r14-" + Guid.NewGuid().ToString("N"));
        var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
        var item = MovieFile(pth);
        var calls = new List<string>();
        var env = MakeEnv(item: item, data: data, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.TriggerSearchOnReacquire = trigger; });
        env.Svc.Sender = req =>
        {
            var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
            var b = req.Content == null ? "" : req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            calls.Add(m + " " + q + " " + b);
            if (m == "GET" && q == "/api/v3/movie") return ArrOk("[{\"id\":7,\"title\":\"Kept\",\"movieFile\":{\"path\":\"" + pth.Replace('\\', '/') + "\"}}]");
            if (m == "GET" && q.StartsWith("/api/v3/movie/7")) return ArrOk("{\"id\":7,\"title\":\"Kept\",\"monitored\":false}");
            if (m == "PUT") return ArrOk("{\"id\":7}");
            if (m == "POST") return ArrOk("{\"id\":1}");
            return ArrOk("[]");
        };
        var s = env.Svc.StubItemCore(item);
        env.Svc.PurgeItem(item.Id.ToString());
        var rc = env.Svc.Reacquire(item.Id.ToString());
        return (calls, rc.ok && s.ok);
    };
    var (callsOn, okOn) = run(true);
    Check("R14 re-request accepted", okOn);
    var cmd = callsOn.FirstOrDefault(c => c.StartsWith("POST"));
    Check("R14 MoviesSearch carries movieIds", cmd != null && cmd.Contains("MoviesSearch") && cmd.Contains("\"movieIds\":[7]"), cmd);
    var (callsOff, okOff) = run(false);
    Check("R15 off = re-mark only, no search command", okOff && !callsOff.Any(c => c.StartsWith("POST")), string.Join(" | ", callsOff));
});
Test("S13 episode archive unmonitors exactly its path-verified Sonarr episode", () =>
{
    var (env, calls, ep) = SonarrEnv(false);
    var item = ep;
    var r = env.Svc.StubItemCore(item);
    Check("S13 stubbed", r.ok, r.message);
    var put = calls.FirstOrDefault(c => c.StartsWith("PUT"));
    Check("S13 episode PUT keeps fields + unmonitored", put != null && put.Contains("/api/v3/episode/11") && put.Contains("\"title\":\"EP2\"") && put.Contains("\"monitored\":false"), put);
    var ent = env.Reg.FindByItem(item.Id.ToString());
    Check("S13 registry links series+episode, not shared", ent != null && ent.SonarrSeriesId == 3 && ent.SonarrEpisodeIds == "11" && !ent.SonarrSharedFile);
});
Test("S14 shared multi-episode file: Sonarr left untouched (conservative)", () =>
{
    var (env, calls, ep) = SonarrEnv(true);
    var item = ep;
    var r = env.Svc.StubItemCore(item);
    Check("S14 stubbed anyway", r.ok, r.message);
    Check("S14 no provider writes at all", !calls.Any(c => c.StartsWith("PUT") || c.StartsWith("POST")), string.Join(" | ", calls));
    var ent = env.Reg.Snapshot().FirstOrDefault(e => e.Kind == "episode");
    Check("S14 flagged shared in registry", ent != null && ent.SonarrSharedFile);
});
Test("S15 episode re-request: re-mark + targeted EpisodeSearch with recorded ids", () =>
{
    var (env, calls, ep) = SonarrEnv(false, c => c.TriggerSearchOnReacquire = true);
    var item = ep;
    var s = env.Svc.StubItemCore(item);
    env.Svc.PurgeItem(item.Id.ToString());
    var rc = env.Svc.Reacquire(item.Id.ToString());
    Check("S15 re-request accepted", s.ok && rc.ok, rc.message);
    var put = calls.LastOrDefault(c => c.StartsWith("PUT"));
    var cmd = calls.LastOrDefault(c => c.StartsWith("POST"));
    Check("S15 re-marked monitored", put != null && put.Contains("\"monitored\":true"), put);
    Check("S15 EpisodeSearch carries episodeIds", cmd != null && cmd.Contains("EpisodeSearch") && cmd.Contains("\"episodeIds\":[11]"), cmd);
});
Test("S16 unstub re-marks the episode (ResmonitorOnUnstub honored)", () =>
{
    var (env, calls, ep) = SonarrEnv(false);
    var item = ep;
    env.Svc.StubItemCore(item);
    calls.Clear();
    var (ok, msg) = env.Svc.UnstubItem(item.Id.ToString(), true);
    Check("S16 unstub ok", ok, msg);
    var put = calls.FirstOrDefault(c => c.StartsWith("PUT"));
    Check("S16 re-monitored", put != null && put.Contains("\"monitored\":true"), put);
});
Test("M13 archive applies [Archived] + notice once; markers survive unstub until the real file is verified back", () =>
{
    var data = Path.Combine(tmpRoot, "m13-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data);
    var r = env.Svc.StubItemCore(item);
    Check("M13 title marker appended", r.ok && item.Name.EndsWith(" [Archived]"), item.Name);
    Check("M13 notice prepended", item.Overview.StartsWith(StubService.OverviewNotice), item.Overview);
    Check("M13 Archived tag added once", item.Tags != null && item.Tags.Count(t => t == StubService.ArchiveTag) == 1, string.Join(",", item.Tags ?? Array.Empty<string>()));
    var (ok, _) = env.Svc.UnstubItem(item.Id.ToString(), false);
    Check("M13 unstub ok", ok);
    Check("M13 markers SURVIVE unstub (title still awaits its file)", item.Name == "T [Archived]" && item.Overview.StartsWith(StubService.OverviewNotice) && item.Tags.Contains(StubService.ArchiveTag), item.Name + " / " + item.Overview);
    File.WriteAllBytes(pth, new byte[400000]); // real file back at the path
    var env2 = MakeEnv(item: item, data: data); // constructor runs Reconcile
    Check("M13 reconcile verified the restore", env2.Reg.FindByItem(item.Id.ToString()).State == "restored");
    Check("M13 markers gone on verified restore, nothing else touched", item.Name == "T" && item.Overview == "" && !item.Tags.Contains(StubService.ArchiveTag), item.Name + " / " + item.Overview);
});
Test("M14 no duplicate markers when one is already present at re-archive", () =>
{
    var data = Path.Combine(tmpRoot, "m14-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data);
    env.Svc.StubItemCore(item);
    env.Svc.UnstubItem(item.Id.ToString(), false);
    File.WriteAllBytes(pth, new byte[400000]); // real file back
    item.Name = "T [Archived]"; item.Overview = StubService.OverviewNotice + "old";
    item.Tags = new[] { "User Tag" };
    var r2 = env.Svc.StubItemCore(item);
    Check("M14 re-archived", r2.ok, r2.message);
    Check("M14 single suffix", item.Name == "T [Archived]", item.Name);
    Check("M14 single notice", item.Overview.Split(StubService.OverviewNotice).Length == 2, item.Overview);
    Check("M14 tag added once, user tag preserved", item.Tags.Count(t => t == StubService.ArchiveTag) == 1 && item.Tags.Contains("User Tag"), string.Join(",", item.Tags));
});
Test("M15 metadata refresh wiping/overwriting markers: strip never eats provider data", () =>
{
    var data = Path.Combine(tmpRoot, "m15-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data);
    env.Svc.StubItemCore(item);
    item.Name = "Provider Refreshed Title"; item.Overview = "Provider overview"; // refresh overwrote our markers
    env.Svc.UnstubItem(item.Id.ToString(), false);
    Check("M15 unstub alone never strips", item.Name == "Provider Refreshed Title", item.Name);
    File.WriteAllBytes(pth, new byte[400000]); // real file back
    _ = MakeEnv(item: item, data: data); // reconcile does the only strip pass
    Check("M15 overwritten metadata untouched by strip", item.Name == "Provider Refreshed Title" && item.Overview == "Provider overview", item.Name + " / " + item.Overview);
});
Test("M17 archive indicators SURVIVE a library refresh (ItemUpdated re-applies; provider data otherwise kept)", () =>
{
    var data = Path.Combine(tmpRoot, "m17-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth);
    var reg = new StubRegistry(data);
    EventHandler<ItemChangeEventArgs> captured = null;
    Func<MethodInfo, object[], object> libCap = (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { captured = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return new List<BaseItem> { item };
        if (m.Name == "GetItemById") return a[0] is Guid g && g == item.Id ? item : null;
        return null;
    };
    var env = MakeEnv(item: item, data: data, reg: reg, cfg: c => c.RestoreOnPlayback = true, libOverride: libCap);
    Check("M17 archived", env.Svc.StubItemCore(item).ok);
    Check("M17 tag applied once", item.Tags.Count(t => t == StubService.ArchiveTag) == 1, string.Join(",", item.Tags));
    // a metadata re-scrape overwrites everything the plugin stamped
    item.Name = "Provider Title"; item.Overview = "Provider overview"; item.Tags = new[] { "Provider Tag" };
    captured?.Invoke(null, new ItemChangeEventArgs { Item = item });
    Check("M17 title marker back", item.Name == "Provider Title [Archived]", item.Name);
    Check("M17 notice back, provider overview kept under the paragraph break", item.Overview == StubService.OverviewNotice + StubService.PlayRestoreNotice + "\n\nProvider overview", item.Overview);
    Check("M17 Archived tag back, provider tag kept", item.Tags.Contains(StubService.ArchiveTag) && item.Tags.Contains("Provider Tag"), string.Join(",", item.Tags));
    // re-applying with everything intact changes nothing (no duplicates, no persist storm)
    captured?.Invoke(null, new ItemChangeEventArgs { Item = item });
    Check("M17 idempotent re-apply", item.Name.EndsWith(" [Archived]") && item.Tags.Count(t => t == StubService.ArchiveTag) == 1 && item.Overview.Split(StubService.OverviewNotice).Length == 2, item.Name);
});
Test("M18 description notice is the fixed wording; the OLD wording is never duplicated and still strips", () =>
{
    Check("M18 notice wording", StubService.OverviewNotice == "ARCHIVED — This video is no longer stored locally. ", StubService.OverviewNotice);
    Check("M18 fixed play sentence wording", StubService.PlayRestoreNotice == "Press Play to request restoration if a compatible provider is configured. ", StubService.PlayRestoreNotice);
    Check("M18 legacy sentences differ from the fixed one", StubService.LegacyPlayRestoreNotice != StubService.PlayRestoreNotice && StubService.LegacyNoProviderRestoreNotice != StubService.PlayRestoreNotice);
    var data = Path.Combine(tmpRoot, "m18-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth);
    item.Overview = StubService.LegacyOverviewNotice + "user text"; // archived by an older version
    var env = MakeEnv(item: item, data: data);
    var r = env.Svc.StubItemCore(item);
    Check("M18 re-archived", r.ok, r.message);
    Check("M18 old notice kept (not duplicated), user text intact", item.Overview == StubService.LegacyOverviewNotice + "user text", item.Overview);
    Check("M18 title + tag still applied", item.Name == "T [Archived]" && item.Tags.Contains(StubService.ArchiveTag), item.Name);
    env.Svc.UnstubItem(item.Id.ToString(), false);
    File.WriteAllBytes(pth, new byte[400000]); // real file back
    _ = MakeEnv(item: item, data: data); // reconcile = the strip pass
    Check("M18 legacy notice strips on verified restore", item.Overview == "user text" && item.Name == "T" && !item.Tags.Contains(StubService.ArchiveTag), item.Name + " / " + item.Overview);
    // (2) an item carrying the old SENTENCE: any marker pass upgrades it to the
    // current wording; a legacy sentence that survives to restore still strips byte-identical
    var dataG = Path.Combine(tmpRoot, "m18g-" + Guid.NewGuid().ToString("N"));
    var pthG = BigFile(Path.Combine(dataG, "T.mkv"), 400000);
    var itemG = MovieFile(pthG);
    itemG.Overview = StubService.OverviewNotice + StubService.LegacyPlayRestoreNotice + "user text";
    var envG = MakeEnv(item: itemG, data: dataG, cfg: c => c.RestoreOnPlayback = true);
    Check("M18g marker pass upgrades the legacy sentence, user text intact", envG.Svc.StubItemCore(itemG).ok && itemG.Overview == StubService.OverviewNotice + StubService.PlayRestoreNotice + "\n\nuser text", itemG.Overview);
    envG.Svc.UnstubItem(itemG.Id.ToString(), false);
    File.WriteAllBytes(pthG, new byte[400000]); // real file back
    itemG.Overview = StubService.OverviewNotice + StubService.LegacyPlayRestoreNotice + "user text"; // never saw a marker pass since
    _ = MakeEnv(item: itemG, data: dataG); // reconcile = the strip pass
    Check("M18g legacy sentence strips on verified restore, text byte-identical", itemG.Overview == "user text", itemG.Overview);
    // (3) a user description that STARTS with a blank line: our break is ours, theirs stays
    var dataH = Path.Combine(tmpRoot, "m18h-" + Guid.NewGuid().ToString("N"));
    var pthH = BigFile(Path.Combine(dataH, "T.mkv"), 400000);
    var itemH = MovieFile(pthH);
    itemH.Overview = "\n\ndouble-start text";
    var envH = MakeEnv(item: itemH, data: dataH, cfg: c => c.RestoreOnPlayback = true);
    Check("M18h archived", envH.Svc.StubItemCore(itemH).ok);
    Check("M18h user's leading blank line kept under our break", itemH.Overview == StubService.OverviewNotice + StubService.PlayRestoreNotice + "\n\n\n\ndouble-start text", itemH.Overview);
    envH.Svc.UnstubItem(itemH.Id.ToString(), false);
    File.WriteAllBytes(pthH, new byte[400000]);
    _ = MakeEnv(item: itemH, data: dataH);
    Check("M18h restore round-trips the user's blank line byte-identical", itemH.Overview == "\n\ndouble-start text", itemH.Overview);
    // (4) legacy item whose description starts with a blank line: the break was never ours there
    var dataI = Path.Combine(tmpRoot, "m18i-" + Guid.NewGuid().ToString("N"));
    var pthI = BigFile(Path.Combine(dataI, "T.mkv"), 400000);
    var itemI = MovieFile(pthI);
    itemI.Overview = StubService.OverviewNotice + StubService.LegacyPlayRestoreNotice + "\n\ndouble-start text";
    var envI = MakeEnv(item: itemI, data: dataI, cfg: c => c.RestoreOnPlayback = true);
    Check("M18i archived", envI.Svc.StubItemCore(itemI).ok);
    envI.Svc.ResweepRestoreSentences();
    Check("M18i resweep keeps the user's leading blank line (legacy had no break)", itemI.Overview == StubService.OverviewNotice + StubService.PlayRestoreNotice + "\n\n\n\ndouble-start text", itemI.Overview);
    envI.Svc.UnstubItem(itemI.Id.ToString(), false);
    File.WriteAllBytes(pthI, new byte[400000]);
    _ = MakeEnv(item: itemI, data: dataI);
    Check("M18i restore keeps the user's leading blank line", itemI.Overview == "\n\ndouble-start text", itemI.Overview);
});
Test("M19 a restart re-applies indicators a refresh wiped while the server was not watching", () =>
{
    var data = Path.Combine(tmpRoot, "m19-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth);
    var reg = new StubRegistry(data);
    var env = MakeEnv(item: item, data: data, reg: reg, cfg: c => c.RestoreOnPlayback = true);
    Check("M19 archived", env.Svc.StubItemCore(item).ok);
    // a refresh overwrote the indicators; the stub file itself is untouched
    item.Name = "Rescraped"; item.Overview = "Fresh provider text"; item.Tags = Array.Empty<string>();
    var env2 = MakeEnv(item: item, data: data, reg: reg, cfg: c => c.RestoreOnPlayback = true); // constructor Reconcile = the restart pass
    Check("M19 indicators back after restart", item.Name == "Rescraped [Archived]" && item.Overview.StartsWith(StubService.OverviewNotice) && item.Tags.Contains(StubService.ArchiveTag), item.Name + " / " + string.Join(",", item.Tags));
    Check("M19 provider text kept under the notice, paragraph break included", item.Overview == StubService.OverviewNotice + StubService.PlayRestoreNotice + "\n\nFresh provider text", item.Overview);
});
Test("M20 a user-created Archived tag is the user's: restore removes only OUR tag", () =>
{
    var data = Path.Combine(tmpRoot, "m20-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth);
    item.Tags = new[] { "Archived" }; // the user tagged it BEFORE the archive
    var env = MakeEnv(item: item, data: data);
    Check("M20 archived", env.Svc.StubItemCore(item).ok);
    Check("M20 no duplicate tag", item.Tags.Count(t => t == StubService.ArchiveTag) == 1, string.Join(",", item.Tags));
    Check("M20 entry records the tag as the USER's", !env.Reg.FindByItem(item.Id.ToString()).TagAdded);
    env.Svc.UnstubItem(item.Id.ToString(), false);
    File.WriteAllBytes(pth, new byte[400000]); // real file back
    var env2 = MakeEnv(item: item, data: data); // reconcile = verified restore + strip
    Check("M20 restored", env2.Reg.FindByItem(item.Id.ToString()).State == "restored");
    Check("M20 user tag SURVIVES the restore; title/notice cleared", item.Tags.Contains("Archived") && item.Name == "T" && item.Overview == "", item.Name + " / " + string.Join(",", item.Tags));
    // control: the tag the plugin itself added still goes on verified restore
    var data3 = Path.Combine(tmpRoot, "m20c-" + Guid.NewGuid().ToString("N"));
    var pth3 = BigFile(Path.Combine(data3, "T.mkv"), 400000);
    var item3 = MovieFile(pth3);
    var envA = MakeEnv(item: item3, data: data3);
    Check("M20c archived", envA.Svc.StubItemCore(item3).ok);
    Check("M20c entry records the tag as OURS", envA.Reg.FindByItem(item3.Id.ToString()).TagAdded);
    envA.Svc.UnstubItem(item3.Id.ToString(), false);
    File.WriteAllBytes(pth3, new byte[400000]);
    var envB = MakeEnv(item: item3, data: data3);
    Check("M20c plugin-added tag removed on verified restore", !item3.Tags.Contains(StubService.ArchiveTag) && item3.Name == "T", string.Join(",", item3.Tags));
});
Test("M21 stale refresh events never re-mark a non-stubbed entry; badge-less strip retry needs no manifest", () =>
{
    var data = Path.Combine(tmpRoot, "m21-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth);
    var reg = new StubRegistry(data);
    EventHandler<ItemChangeEventArgs> captured = null;
    Func<MethodInfo, object[], object> libCap = (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { captured = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return new List<BaseItem> { item };
        if (m.Name == "GetItemById") return a[0] is Guid g && g == item.Id ? item : null;
        return null;
    };
    var env = MakeEnv(item: item, data: data, reg: reg, libOverride: libCap);
    Check("M21 archived", env.Svc.StubItemCore(item).ok);
    // the entry gets restored (registry says so); a STALE refresh event for the same
    // item arrives afterwards - it must never put the markers back
    reg.Mutate(item.Id.ToString(), x => x.State = "restored");
    item.Name = "T"; item.Overview = ""; item.Tags = Array.Empty<string>();
    captured?.Invoke(null, new ItemChangeEventArgs { Item = item });
    Check("M21 stale event does NOT re-mark a restored entry", item.Name == "T" && !item.Overview.StartsWith(StubService.OverviewNotice) && !item.Tags.Contains(StubService.ArchiveTag), item.Name + " / " + item.Overview);
    // badge-less deferred cleanup: state restored + MarkersPending but NO manifest on
    // disk - the retry must still run on the next item update
    var data2 = Path.Combine(tmpRoot, "m21b-" + Guid.NewGuid().ToString("N"));
    var pth2 = BigFile(Path.Combine(data2, "T.mkv"), 400000);
    var item2 = MovieFile(pth2);
    var reg2 = new StubRegistry(data2);
    EventHandler<ItemChangeEventArgs> captured2 = null;
    Func<MethodInfo, object[], object> libCap2 = (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { captured2 = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return new List<MediaBrowser.Model.Entities.VirtualFolderInfo>
        { new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = Guid.Empty.ToString(), Name = "default", Locations = new[] { tmpRoot, data2 } } };
        if (m.Name == "GetItemList") return new List<BaseItem> { item2 };
        if (m.Name == "GetItemById") return a[0] is Guid g && g == item2.Id ? item2 : null;
        return null;
    };
    var env2 = MakeEnv(item: item2, data: data2, reg: reg2, persistResult: true, libOverride: libCap2);
    Check("M21b archived", env2.Svc.StubItemCore(item2).ok);
    reg2.Mutate(item2.Id.ToString(), x => { x.State = "restored"; x.MarkersPending = true; });
    Check("M21b no manifest on disk", !File.Exists(StubBadge.ManifestPath(data2, item2.Id.ToString())));
    captured2?.Invoke(null, new ItemChangeEventArgs { Item = item2 });
    Check("M21b badge-less pending strip retried without a manifest", !reg2.FindByItem(item2.Id.ToString()).MarkersPending && item2.Name == "T", item2.Name);
});
Test("M22 a deferred marker persist is retried even though the in-memory markers already look right", () =>
{
    var data = Path.Combine(tmpRoot, "m22-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth);
    var reg = new StubRegistry(data);
    var env = MakeEnv(item: item, data: data, reg: reg, persistResult: false); // repository DEFERS
    Check("M22 archived", env.Svc.StubItemCore(item).ok);
    Check("M22 markers present in memory", item.Name.EndsWith(" [Archived]") && item.Tags.Contains(StubService.ArchiveTag), item.Name);
    Check("M22 apply flagged PENDING (persist deferred)", reg.FindByItem(item.Id.ToString()).ApplyPending);
    var env2 = MakeEnv(item: item, data: data, reg: reg, persistResult: true); // ctor Reconcile = the retry pass
    Check("M22 retry cleared the flag (markers already correct in memory)", !reg.FindByItem(item.Id.ToString()).ApplyPending);
    // INLINE recursion pin: the persist raises ItemUpdated INLINE (exactly like Jellyfin) -
    // an unchanged apply-pending retry must not bounce into itself (unguarded, that is a
    // StackOverflow, which no catch can stop; this test would die instead of reporting).
    var dataR = Path.Combine(tmpRoot, "m22r-" + Guid.NewGuid().ToString("N"));
    var itemR = MovieFile(BigFile(Path.Combine(dataR, "T.mkv"), 400000));
    var regR = new StubRegistry(dataR);
    EventHandler<ItemChangeEventArgs> capturedR = null;
    Func<MethodInfo, object[], object> libCapR = (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { capturedR = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return new List<MediaBrowser.Model.Entities.VirtualFolderInfo>
        { new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = Guid.Empty.ToString(), Name = "default", Locations = new[] { tmpRoot, dataR } } };
        if (m.Name == "GetItemList") return new List<BaseItem> { itemR };
        if (m.Name == "GetItemById") return a[0] is Guid g && g == itemR.Id ? itemR : null;
        return null;
    };
    var envR = MakeEnv(item: itemR, data: dataR, reg: regR, libOverride: libCapR,
        svcFactory: (lib, ud, users, reg2, sess, log) => new EventFiringStubService(lib, ud, users, reg2, sess, log));
    var ef = (EventFiringStubService)envR.Svc;
    ef.OnPersist = it => capturedR?.Invoke(null, new ItemChangeEventArgs { Item = it }); // the INLINE bounce, exactly like Jellyfin
    Check("M22r archived (every persist deferred)", envR.Svc.StubItemCore(itemR).ok);
    Check("M22r apply pending after the deferred persist", regR.FindByItem(itemR.Id.ToString()).ApplyPending);
    ef.Result = true; // the repository accepts from here on; inline events keep firing
    capturedR?.Invoke(null, new ItemChangeEventArgs { Item = itemR });
    Check("M22r retry stuck WITHOUT inline recursion (one extra persist, flag cleared)",
        !regR.FindByItem(itemR.Id.ToString()).ApplyPending && ef.PersistCount == 2, "persistCount=" + ef.PersistCount);
});
Test("M23 upgrade: an OLD badge is re-stamped centered from the stashed original (no double-darkening, original intact)", () =>
{
    var data = Path.Combine(tmpRoot, "m23-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    WriteStub(pth, "op-m23");
    var item = MovieFile(pth);
    byte[] orig;
    using (var b = new SkiaSharp.SKBitmap(120, 180))
    {
        b.Erase(SkiaSharp.SKColors.Blue);
        using var img = SkiaSharp.SKImage.FromBitmap(b);
        using var d = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        orig = d.ToArray();
    }
    var oldBadge = (byte[])orig.Clone(); oldBadge[10] ^= 0xFF; // an outdated badge: definitely NOT the current composite
    var iid = item.Id.ToString();
    var bp = StubBadge.BadgePathFor(data, iid, "Primary", false);
    var op = StubBadge.OrigPath(data, iid, "Primary");
    Directory.CreateDirectory(StubBadge.ImagesFolder(data, iid));
    File.WriteAllBytes(op, orig);
    File.WriteAllBytes(bp, oldBadge);
    var fakeProviderPath = Path.Combine(data, "cache", "poster.jpg"); // manifest OrigPath stays as an older build wrote it
    File.WriteAllText(StubBadge.ManifestPath(data, iid), Newtonsoft.Json.JsonConvert.SerializeObject(
        new List<StubBadgeManifestEntry> { new() { Type = "Primary", OrigPath = fakeProviderPath, BadgePath = bp } }));
    item.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = bp, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    item.Name = "T [Archived]"; item.Overview = StubService.OverviewNotice; item.Tags = new[] { StubService.ArchiveTag }; // markers present: isolate the badge
    var reg = new StubRegistry(data);
    PutEntry(reg, iid, pth, "stubbed", "op-m23");
    var env = MakeEnv(item: item, data: data, reg: reg); // ctor Reconcile = the upgrade pass
    Check("M23 old badge replaced by the current centered composite", File.ReadAllBytes(bp).SequenceEqual(StubBadge.Composite(orig)));
    Check("M23 stashed original untouched", File.ReadAllBytes(op).SequenceEqual(orig));
    Check("M23 manifest OrigPath semantics preserved (restore repoint unchanged)",
        Newtonsoft.Json.JsonConvert.DeserializeObject<List<StubBadgeManifestEntry>>(File.ReadAllText(StubBadge.ManifestPath(data, iid)))[0].OrigPath == fakeProviderPath);
    Check("M23 item still points at its badge path", item.ImageInfos[0].Path == bp && !StubBadge.IsBadgePath(data, op));
    var env2 = MakeEnv(item: item, data: data, reg: reg); // second pass: current -> no rewrite
    Check("M23 re-apply is a no-op (never double-darkened)", File.ReadAllBytes(bp).SequenceEqual(StubBadge.Composite(orig)));
});
Test("M24 the restore sentence is FIXED self-qualifying text - provider config never changes it", () =>
{
    Check("M24 legacy wording survives only as strip-only constants", StubService.LegacyPlayRestoreNotice.Length > 0 && StubService.LegacyNoProviderRestoreNotice.Length > 0);
    var want = StubService.OverviewNotice + StubService.PlayRestoreNotice;
    // (a) no provider at all -> the SAME fixed sentence (self-qualifying; M17/M19/PR18 pin it end to end)
    var dataA = Path.Combine(tmpRoot, "m24a-" + Guid.NewGuid().ToString("N"));
    var itemA = MovieFile(BigFile(Path.Combine(dataA, "T.mkv"), 400000));
    var envA = MakeEnv(item: itemA, data: dataA, cfg: c => c.RestoreOnPlayback = true); // explicit: the notice only renders when the feature is on
    Check("M24a archived", envA.Svc.StubItemCore(itemA).ok);
    Check("M24a no provider -> same fixed sentence", itemA.Overview == want, itemA.Overview.Substring(0, Math.Min(90, itemA.Overview.Length)));
    // (b) Radarr link resolved at archive time -> the promise
    var dataB = Path.Combine(tmpRoot, "m24b-" + Guid.NewGuid().ToString("N"));
    var itemB = MovieFile(BigFile(Path.Combine(dataB, "T", "T.mkv"), 400000));
    var envB = MakeEnv(item: itemB, data: dataB, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = true; });
    envB.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        if (m == "GET" && q == "/api/v3/movie")
            return ArrOk("[{\"id\":8,\"path\":\"" + Path.Combine(dataB, "T").Replace('\\', '/') + "\",\"movieFile\":{\"path\":\"" + Path.Combine(dataB, "T", "T.mkv").Replace('\\', '/') + "\"}}]");
        return ArrOk("[]");
    };
    Check("M24b archived", envB.Svc.StubItemCore(itemB).ok);
    Check("M24b Radarr link -> identical sentence, link recorded", itemB.Overview == want && envB.Reg.FindByItem(itemB.Id.ToString()).RadarrMovieId == 8, itemB.Overview.Substring(0, Math.Min(90, itemB.Overview.Length)));
    // (c) Seerr identity only (no Radarr at all) -> the promise
    var dataC = Path.Combine(tmpRoot, "m24c-" + Guid.NewGuid().ToString("N"));
    var pthC = BigFile(Path.Combine(dataC, "T.mkv"), 400000);
    WriteStub(pthC, "op-m24c");
    var itemC = MovieFile(pthC);
    itemC.Name = "Rescraped"; itemC.Overview = ""; itemC.Tags = Array.Empty<string>();
    var regC = new StubRegistry(dataC);
    PutEntry(regC, itemC.Id.ToString(), pthC, "stubbed", "op-m24c");
    regC.Mutate(itemC.Id.ToString(), x => x.SeerrTmdbId = "321");
    var envC = MakeEnv(item: itemC, data: dataC, reg: regC, cfg: c => { c.SeerrEnabled = true; c.SeerrUrl = "http://seerr.test"; c.SeerrApiKey = "sk"; c.RestoreOnPlayback = true; });
    Check("M24c Seerr fallback -> identical sentence", itemC.Overview == want, itemC.Overview);
    // (d) setting off -> no sentence either way
    var dataD = Path.Combine(tmpRoot, "m24d-" + Guid.NewGuid().ToString("N"));
    var itemD = MovieFile(BigFile(Path.Combine(dataD, "T.mkv"), 400000));
    var envD = MakeEnv(item: itemD, data: dataD, cfg: c => { c.RestoreOnPlayback = false; });
    Check("M24d archived", envD.Svc.StubItemCore(itemD).ok);
    Check("M24d setting off -> bare notice", itemD.Overview == StubService.OverviewNotice, itemD.Overview);
    // (e) Seerr-only title: the SAME fixed sentence - the notice never queries availability
    var dataE = Path.Combine(tmpRoot, "m24e-" + Guid.NewGuid().ToString("N"));
    var itemE = MovieFile(BigFile(Path.Combine(dataE, "T.mkv"), 400000));
    itemE.ProviderIds[MediaBrowser.Model.Entities.MetadataProvider.Tmdb.ToString()] = "321";
    var envE = MakeEnv(item: itemE, data: dataE, cfg: c => { c.SeerrEnabled = true; c.SeerrUrl = "http://seerr.test"; c.SeerrApiKey = "sk"; c.RestoreOnPlayback = true; });
    Check("M24e archived", envE.Svc.StubItemCore(itemE).ok);
    Check("M24e Seerr-only (live identity) -> identical sentence", itemE.Overview == want, itemE.Overview.Substring(0, Math.Min(90, itemE.Overview.Length)));
    // (f) the original description is kept verbatim under the notice (paragraph break)
    // and comes back byte-identical when restore strips ONLY our notice
    var dataF = Path.Combine(tmpRoot, "m24f-" + Guid.NewGuid().ToString("N"));
    var pthF = BigFile(Path.Combine(dataF, "T.mkv"), 400000);
    var itemF = MovieFile(pthF);
    itemF.Overview = "Original description";
    var envF = MakeEnv(item: itemF, data: dataF, cfg: c => c.RestoreOnPlayback = true);
    Check("M24f archived", envF.Svc.StubItemCore(itemF).ok);
    Check("M24f description kept verbatim under a paragraph break", itemF.Overview == want + "\n\nOriginal description", itemF.Overview.Substring(0, Math.Min(90, itemF.Overview.Length)));
    envF.Svc.UnstubItem(itemF.Id.ToString(), false);
    File.WriteAllBytes(pthF, new byte[400000]); // real file lands
    _ = MakeEnv(item: itemF, data: dataF); // reconcile = the strip pass
    Check("M24f restore strips ONLY our notice - description byte-identical", itemF.Overview == "Original description" && itemF.Name == "T", itemF.Name + " | " + itemF.Overview);
});
Test("H16 dashboard save keeps the stored selection when library discovery fails", () =>
{
    string html = FindConfigPage();
    Check("H16 page found", html != null);
    Check("H16 sync guarded when discovery failed", html != null && html.Contains("if (!aodLibsOk) return false;"));
    Check("H16 ok flag only on rendered checkboxes", html != null && html.Contains("aodLibsOk = true;"));
    Check("H16 submit reports kept selection", html != null && html.Contains("stored library selection was kept"));
    Check("H16 save disabled until config loads", html != null && html.Contains("id=\"AodSaveBtn\" disabled"));
    Check("H16 save enabled only after prefill succeeded", html != null && html.Contains("aodSaveReady();"));
    Check("H16 load failure keeps save blocked + explains", html != null && html.Contains("Save stays disabled") && html.Contains("aodSaveBlocked"));
    Check("H16 submit re-checks the load guard", html != null && html.Contains("if (!aodCfgLoaded)"));
});
Test("H16b dashboard list actions match what the backend accepts", () =>
{
    string html = FindConfigPage();
    Check("H16b page found", html != null);
    html ??= "";
    // missing entries are re-requestable (Reacquire accepts them) - they must be listed
    Check("H16b missing entries listed for re-request", html.Contains("e.State === 'missing'"));
    // re-requested: a request is already outstanding - Reacquire would be rejected,
    // so the row must carry guidance instead of a dead button
    Check("H16b re-requested shows guidance, not a dead button", html.Contains("A re-request is already outstanding"));
    // manual restoration guidance must name the original path and filename
    Check("H16b manual guidance names the original path and filename", html.Contains("original path and filename shown above"));
    // an unsuccessful/unreachable list load must surface an escaped error, never an empty list
    Check("H16b list-load error honest + escaped", html.Contains("The archive list could not be loaded") && html.Contains("aodEsc(err.message)"));
});

// ================= restoration completion, marker policy, play-to-restore =================
Test("S17 standard season-folder layout still matches the series (boundary-aware)", () =>
{
    var (env, calls, ep) = SonarrEnv(false, seasonFolder: true);
    var r = env.Svc.StubItemCore(ep);
    Check("S17 stubbed", r.ok, r.message);
    var put = calls.FirstOrDefault(c => c.StartsWith("PUT"));
    Check("S17 episode linked + unmonitored", put != null && put.Contains("/api/v3/episode/11") && put.Contains("\"monitored\":false"), put);
    var ent = env.Reg.FindByItem(ep.Id.ToString());
    Check("S17 registry links series+episode", ent != null && ent.SonarrSeriesId == 3 && ent.SonarrEpisodeIds == "11");
});
Test("S18 ambiguous series match refuses to guess (no provider link, archive ok)", () =>
{
    // two series both covering the file folder (one nested inside the other's season dir)
    var data = Path.Combine(tmpRoot, "s18-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); var seasonDir = Path.Combine(showDir, "Season 1");
    Directory.CreateDirectory(seasonDir);
    var ep = new FakeEpisode(); ep.Id = Guid.NewGuid(); ep.Name = "EP2"; ep.ParentIndexNumber = 1; ep.IndexNumber = 2;
    ep.Path = BigFile(Path.Combine(seasonDir, "S01E02.mkv"), 400000);
    var calls = new List<string>();
    var env = MakeEnv(item: ep, data: data, cfg: c => { c.StubEpisodes = true; c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; });
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q == "/api/v3/series")
            return ArrOk("[{\"id\":3,\"path\":\"" + showDir.Replace('\\', '/') + "\"},{\"id\":9,\"path\":\"" + seasonDir.Replace('\\', '/') + "\"}]");
        return ArrOk("[]");
    };
    var r = env.Svc.StubItemCore(ep);
    Check("S18 archive still succeeds", r.ok, r.message);
    var ent = env.Reg.FindByItem(ep.Id.ToString());
    Check("S18 no series/episode link on ambiguity", ent != null && ent.SonarrSeriesId == null && string.IsNullOrEmpty(ent.SonarrEpisodeIds));
    Check("S18 zero provider writes", !calls.Any(c => c.StartsWith("PUT") || c.StartsWith("POST")), string.Join(" | ", calls));
});
Test("S19 episode-file path mismatch: series kept, episode refused (no unmonitor)", () =>
{
    var data = Path.Combine(tmpRoot, "s19-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var ep = new FakeEpisode(); ep.Id = Guid.NewGuid(); ep.Name = "EP2"; ep.ParentIndexNumber = 1; ep.IndexNumber = 2;
    ep.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var calls = new List<string>();
    var env = MakeEnv(item: ep, data: data, cfg: c => { c.StubEpisodes = true; c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; });
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q == "/api/v3/series") return ArrOk("[{\"id\":3,\"path\":\"" + showDir.Replace('\\', '/') + "\"}]");
        if (m == "GET" && q.StartsWith("/api/v3/episode?")) return ArrOk("[{\"id\":11,\"seasonNumber\":1,\"episodeNumber\":2,\"episodeFileId\":21}]");
        if (m == "GET" && q.StartsWith("/api/v3/episodefile/21")) return ArrOk("{\"id\":21,\"path\":\"" + Path.Combine(showDir, "SomeOther.mkv").Replace('\\', '/') + "\"}");
        return ArrOk("[]");
    };
    var r = env.Svc.StubItemCore(ep);
    Check("S19 archive ok", r.ok, r.message);
    var ent = env.Reg.FindByItem(ep.Id.ToString());
    Check("S19 series linked, episode refused", ent != null && ent.SonarrSeriesId == 3 && string.IsNullOrEmpty(ent.SonarrEpisodeIds) && !ent.SonarrSharedFile);
    Check("S19 no provider writes", !calls.Any(c => c.StartsWith("PUT") || c.StartsWith("POST")), string.Join(" | ", calls));
});
Test("R16 Radarr identity: full file path wins; folder match needs NO competing file record", () =>
{
    // movie 7: same FILENAME as our file but a different folder -> decoy, must not match
    // movie 8: same folder, NO file record on the movie -> legitimate folder match
    var data = Path.Combine(tmpRoot, "r16-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "Movie.mkv"), 400000);
    var item = MovieFile(pth);
    var calls = new List<string>();
    var env = MakeEnv(item: item, data: data, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        var b = req.Content == null ? "" : req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        calls.Add(m + " " + q + " " + b);
        if (m == "GET" && q == "/api/v3/movie")
            return ArrOk("[{\"id\":7,\"title\":\"Decoy\",\"movieFile\":{\"path\":\"" + Path.Combine(data, "Other", "Movie.mkv").Replace('\\', '/') + "\"}},{ \"id\":8,\"title\":\"Real\",\"path\":\"" + Path.Combine(data, "T").Replace('\\', '/') + "\"}]");
        if (m == "GET" && q.StartsWith("/api/v3/movie/8")) return ArrOk("{\"id\":8,\"title\":\"Real\",\"monitored\":true}");
        if (m == "PUT") return ArrOk("{\"id\":8}");
        return ArrOk("[]");
    };
    var r = env.Svc.StubItemCore(item);
    Check("R16 stubbed", r.ok, r.message);
    var ent = env.Reg.FindByItem(item.Id.ToString());
    Check("R16 folder match picked the right movie (not the filename decoy)", ent != null && ent.RadarrMovieId == 8);
    var put = calls.FirstOrDefault(c => c.StartsWith("PUT"));
    Check("R16 unmonitor targeted movie 8", put != null && put.Contains("/api/v3/movie/8"), put ?? "(no PUT at all)");
    // HARDENED CASE: movie 9 claims the SAME folder but its OWN file record is a
    // different file -> the folder match is ambiguous -> NO link and NO side
    // effects on anybody (linking would unmonitor a title nobody archived).
    var data2 = Path.Combine(tmpRoot, "r16b-" + Guid.NewGuid().ToString("N"));
    var pth2 = BigFile(Path.Combine(data2, "T", "Movie.mkv"), 400000);
    var item2 = MovieFile(pth2);
    int puts2 = 0;
    var env2 = MakeEnv(item: item2, data: data2, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    env2.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        if (m == "GET" && q == "/api/v3/movie")
            return ArrOk("[{\"id\":8,\"title\":\"Real\",\"path\":\"" + Path.Combine(data2, "T").Replace('\\', '/') + "\"},{ \"id\":9,\"title\":\"Neighbour\",\"path\":\"" + Path.Combine(data2, "T").Replace('\\', '/') + "\",\"movieFile\":{\"path\":\"" + Path.Combine(data2, "T", "Z.mkv").Replace('\\', '/') + "\"}]}]");
        if (m == "PUT") { puts2++; return ArrOk("{\"id\":8}"); }
        return ArrOk("[]");
    };
    var r2 = env2.Svc.StubItemCore(item2);
    Check("R16 competing file record refuses the link (archive still ok)", r2.ok && env2.Reg.FindByItem(item2.Id.ToString()).RadarrMovieId == null, r2.message);
    Check("R16 nobody unmonitored on ambiguity", puts2 == 0, "puts=" + puts2);
});
Test("R17 two movies claiming one folder: no provider link (archive ok)", () =>
{
    var data = Path.Combine(tmpRoot, "r17-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var folder = Path.Combine(data, "T").Replace('\\', '/');
    var env = MakeEnv(item: item, data: data, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        if (m == "GET" && q == "/api/v3/movie")
            return ArrOk("[{\"id\":7,\"path\":\"" + folder + "\"},{\"id\":8,\"path\":\"" + folder + "\"}]");
        return ArrOk("[]");
    };
    var r = env.Svc.StubItemCore(item);
    Check("R17 archive ok", r.ok, r.message);
    var ent = env.Reg.FindByItem(item.Id.ToString());
    Check("R17 no movie link on ambiguity", ent != null && ent.RadarrMovieId == null);
});
Test("R18 Radarr unmonitor failure surfaces a warning; archive and identity survive; ONE attempt", () =>
{
    // fix-4 regression (XD1-XD5 pattern): a failing unmonitor PUT used to be swallowed
    // silently - the archive succeeded, the title silently stayed monitored, and the
    // operator never heard. Now the error is captured and logged (Sonarr parity).
    var data = Path.Combine(tmpRoot, "r18-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "Heat.mkv"), 400000);
    var item = MovieFile(pth, "Heat");
    var folder = Path.Combine(data, "T").Replace('\\', '/');
    var file = Path.Combine(data, "T", "Heat.mkv").Replace('\\', '/');
    var warns = new List<string>();
    var puts = 0;
    var env = MakeEnv(item: item, data: data,
        cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; },
        svcFactory: (lib, ud, users, reg, sess, _) => new StubService(lib, ud, users, reg, sess, WarnLogger<StubService>(warns)));
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        if (m == "GET" && q == "/api/v3/movie")
            return ArrOk("[{\"id\":8,\"title\":\"Heat\",\"path\":\"" + folder + "\",\"movieFile\":{\"path\":\"" + file + "\"}}]");
        if (m == "GET" && q.StartsWith("/api/v3/movie/8")) return ArrOk("{\"id\":8,\"title\":\"Heat\",\"monitored\":true}");
        if (m == "PUT") { puts++; return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError) { Content = new System.Net.Http.StringContent("{}") }; }
        return ArrOk("[]");
    };
    var r = env.Svc.StubItemCore(item);
    Check("R18 archive ok despite provider failure", r.ok, r.message);
    Check("R18 identity still recorded", env.Reg.FindByItem(item.Id.ToString())?.RadarrMovieId == 8);
    Check("R18 exactly one unmonitor attempt (no retry loop)", puts == 1, "puts=" + puts);
    Check("R18 warning surfaced, not swallowed", warns.Any(w => w.Contains("Radarr unmonitor failed") && w.Contains("Heat")), string.Join(" || ", warns));
});

Test("BG4 unparseable item id: a failed lookup keeps flags and stash (never disappearance)", () =>
{
    var data = Path.Combine(tmpRoot, "bg4-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var stash = StubBadge.ImagesFolder(data, "not-a-guid");
    Directory.CreateDirectory(stash); File.WriteAllText(Path.Combine(stash, "orig-poster.jpg"), "x");
    var env = MakeEnv(item: null, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemById") return null;
        return null;
    });
    env.Reg.Put(new StubEntry { ItemId = "not-a-guid", Title = "T", Path = Path.Combine(data, "t.mkv"), Kind = "movie", State = "restored", OpId = "o", MarkersPending = true });
    env.Reg.Save();
    env.Svc.Reconcile();
    var e = env.Reg.FindByItem("not-a-guid");
    Check("BG4 flags kept + stash kept on unparseable id", e != null && e.MarkersPending && Directory.Exists(stash) && File.Exists(Path.Combine(stash, "orig-poster.jpg")), "pending=" + e?.MarkersPending);
});

// ---- BG: orphaned badge stash is dropped ONLY on positively-established disappearance ----

Test("BG1 a FAILED item lookup is not disappearance: flags and stash stay", () =>
{
    var data = Path.Combine(tmpRoot, "bg1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var id = Guid.NewGuid();
    var stash = StubBadge.ImagesFolder(data, id.ToString());
    Directory.CreateDirectory(stash); File.WriteAllText(Path.Combine(stash, "orig-poster.jpg"), "x");
    var env = MakeEnv(item: null, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemById") throw new InvalidOperationException("db busy");
        return null;
    });
    env.Reg.Put(new StubEntry { ItemId = id.ToString(), Title = "T", Path = Path.Combine(data, "t.mkv"), Kind = "movie", State = "restored", OpId = "o", MarkersPending = true });
    env.Reg.Save();
    env.Svc.Reconcile();
    var e = env.Reg.FindByItem(id.ToString());
    Check("BG1 flags kept on lookup failure", e != null && e.MarkersPending && Directory.Exists(stash), "pending=" + e?.MarkersPending + " stash=" + Directory.Exists(stash));
});

Test("BG2 a POSITIVELY vanished item drops the orphaned stash; the record and history stay", () =>
{
    var data = Path.Combine(tmpRoot, "bg2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var id = Guid.NewGuid();
    var stash = StubBadge.ImagesFolder(data, id.ToString());
    Directory.CreateDirectory(stash); File.WriteAllText(Path.Combine(stash, "orig-poster.jpg"), "x");
    var env = MakeEnv(item: null, data: data); // default proxy: GetItemById -> null (positively gone)
    env.Reg.Put(new StubEntry { ItemId = id.ToString(), Title = "T", Path = Path.Combine(data, "t.mkv"), Kind = "movie", State = "restored", OpId = "o", MarkersPending = true, StubbedAt = "2026-01-01T00:00:00Z" });
    env.Reg.Save();
    env.Svc.Reconcile();
    var e = env.Reg.FindByItem(id.ToString());
    Check("BG2 flags cleared + stash dropped", e != null && !e.MarkersPending && !Directory.Exists(stash), "pending=" + e?.MarkersPending + " stash=" + Directory.Exists(stash));
    Check("BG2 record + history kept", e != null && e.State == "restored" && e.OpId == "o" && e.StubbedAt == "2026-01-01T00:00:00Z");
});

// ---- restore & maintenance regressions ----
Test("SW1 missing state: Unstub refuses honestly with guidance, state untouched", () =>
{
    var data = Path.Combine(tmpRoot, "sw1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "T", "Movie.mkv"); // NO file: the placeholder is gone
    var id = Guid.NewGuid().ToString();
    var reg = new StubRegistry(data);
    PutEntry(reg, id, pth, "missing", "opSW1");
    var calls = new List<string>();
    var env = MakeEnv(data: data, reg: reg, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    env.Svc.Sender = req => { calls.Add(req.Method.ToString() + " " + req.RequestUri.PathAndQuery); return ArrOk("[]"); };
    var (ok, msg) = env.Svc.UnstubItem(id, true);
    Check("SW1 refused with guidance", !ok && msg.Contains("Drop the real file back") && msg.Contains("Reacquire"), msg);
    Check("SW1 guidance carries the FULL recorded path (file, not just folder)", msg.Contains(pth), msg);
    Check("SW1 state untouched", EntryState(reg, pth) == "missing", EntryState(reg, pth) ?? "null");
    Check("SW1 zero provider calls", calls.Count == 0, string.Join(" | ", calls));
});
Test("SW2 missing + real file dropped back -> reconciled to restored", () =>
{
    var data = Path.Combine(tmpRoot, "sw2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "T", "Movie.mkv"), 400000);
    var item = MovieFile(pth);
    var reg = new StubRegistry(data);
    PutEntry(reg, item.Id.ToString(), pth, "missing", "opSW2");
    _ = MakeEnv(item: item, data: data, reg: reg); // constructor runs Reconcile
    Check("SW2 restored on a verified real file", EntryState(reg, pth) == "restored", EntryState(reg, pth) ?? "null");
    Check("SW2 file untouched", new FileInfo(pth).Length == 400000);
    Check("SW2 no archive markers on a restored title", !(item.Overview ?? "").Contains(StubService.OverviewNotice), item.Overview ?? "");
});
Test("SW3 dead-end fix e2e: commit save fails -> restart -> file gone -> missing -> Reacquire accepted", () =>
{
    var data = Path.Combine(tmpRoot, "sw3-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "T", "Movie.mkv"), 400000);
    var item = MovieFile(pth);
    var fileJson = "{\"id\":8,\"title\":\"Real\",\"monitored\":true}";
    var listing = "[{\"id\":8,\"title\":\"Real\",\"movieFile\":{\"path\":\"" + pth.Replace('\\', '/') + "\"}}]";
    // 1. archive with the POST-SWAP registry commit failing (FailFrom 2: intent ok, commit fails)
    var reg1 = new FailAfterSave(data) { FailFrom = 2 };
    var env1 = MakeEnv(item: item, data: data, reg: reg1, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    env1.Svc.Sender = req => req.RequestUri.PathAndQuery == "/api/v3/movie" ? ArrOk(listing) : ArrOk(fileJson);
    var r1 = env1.Svc.StubItemCore(item);
    Check("SW3 honest recovery-pending verdict", r1.ok && r1.message.Contains("recovery"), r1.message);
    // 2. restart: startup recovery finishes the interrupted commit
    var reg2 = new StubRegistry(data);
    _ = MakeEnv(item: item, data: data, reg: reg2, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    Check("SW3 recovered to stubbed after restart", EntryState(reg2, pth) == "stubbed", EntryState(reg2, pth) ?? "null");
    // 3. the library/user delete takes the placeholder away -> Reconcile calls it missing
    File.Delete(pth);
    var reg3 = new StubRegistry(data);
    var env3 = MakeEnv(item: item, data: data, reg: reg3, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    Check("SW3 confirmed absence -> missing (never 'restored')", EntryState(reg3, pth) == "missing", EntryState(reg3, pth) ?? "null");
    // 4. THE DEAD END: Reacquire must accept the re-request (nothing to lose - no file)
    var puts = new List<string>();
    env3.Svc.Sender = req => { var q = req.RequestUri.PathAndQuery; puts.Add(req.Method.ToString() + " " + q); return q == "/api/v3/movie" ? ArrOk(listing) : ArrOk(fileJson); };
    var (okR, msgR) = env3.Svc.Reacquire(item.Id.ToString());
    Check("SW3 Reacquire accepted from missing", okR && msgR.Contains("accepted"), msgR);
    Check("SW3 state re-requested", EntryState(reg3, pth) == "re-requested", EntryState(reg3, pth) ?? "null");
    Check("SW3 re-marked monitored on the verified movie", puts.Any(p => p.StartsWith("PUT") && p.Contains("/api/v3/movie/8")), string.Join(" | ", puts));
});
Test("SW6 StubSizeBytes honored: the stub is padded to the configured size", () =>
{
    var data = Path.Combine(tmpRoot, "sw6-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "T", "Movie.mkv"), 400000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data, cfg: c => { c.StubSizeBytes = 5000; });
    Check("SW6 archived", env.Svc.StubItemCore(item).ok);
    Check("SW6 stub padded to the configured size", new FileInfo(pth).Length == 5000, new FileInfo(pth).Length.ToString());
    Check("SW6 identity still a confirmed stub", StubFormat.Inspect(pth).IsConfirmedStub);
    var ent = env.Reg.FindByItem(item.Id.ToString());
    Check("SW6 original size recorded", ent != null && ent.OriginalSize == 400000);
    // default size stands when unset
    var pth2 = BigFile(Path.Combine(data, "T2", "Movie.mkv"), 400000);
    var item2 = MovieFile(pth2);
    var env2 = MakeEnv(item: item2, data: data);
    Check("SW6 default stub size", env2.Svc.StubItemCore(item2).ok && new FileInfo(pth2).Length == 3000, new FileInfo(pth2).Length.ToString());
});
Test("SW7 registry resolve reloads entries (no restart needed)", () =>
{
    var data = Path.Combine(tmpRoot, "sw7-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "v.mkv");
    WriteStub(pth, "opSW7");
    var id = Guid.NewGuid().ToString();
    var reg = new StubRegistry(data);
    PutEntry(reg, id, pth, "stubbed", "opSW7");
    reg.Save();
    var goodContent = File.ReadAllText(Path.Combine(data, "registry.json"));
    File.WriteAllText(Path.Combine(data, "registry.json"), "{ garbage !!!");
    var reg2 = new StubRegistry(data);
    Check("SW7 lockout flagged, entries empty", reg2.CorruptionDetected && reg2.Snapshot().Count == 0);
    // operator restores registry.json (here: from the captured good copy) and resolves
    File.WriteAllText(Path.Combine(data, "registry.json"), goodContent);
    Check("SW7 resolve ok", reg2.ResolveCorruption());
    Check("SW7 entries reloaded without a restart", reg2.FindByItem(id) != null && reg2.FindByItem(id).State == "stubbed");
    Check("SW7 lock marker gone", !File.Exists(Path.Combine(data, "registry.corruption.lock")));
});
Test("SW8 verified purge/unstub push Jellyfin's native library-change notification (refusals and metadata-changing archives do not double-fire)", () =>
{
    var data = Path.Combine(tmpRoot, "sw8-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var notify = new List<BaseItem>();
    var reasons = new List<ItemUpdateType>();
    var throwOnNotify = false;
    Func<MethodInfo, object[], object> NotifyLibFor(BaseItem it) => (m, a) =>
    {
        if (m.Name == "UpdateItemAsync")
        {
            if (throwOnNotify) throw new InvalidOperationException("notify boom");
            notify.Add((BaseItem)a[0]);
            reasons.Add((ItemUpdateType)a[2]);
            return null;
        }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (it == null) return null;
        if (m.Name == "GetItemList") return new List<BaseItem> { it };
        if (m.Name == "GetItemById") return a[0] is Guid g && g == it.Id ? it : null;
        return null;
    };
    var pth = BigFile(Path.Combine(data, "T", "Movie.mkv"), 400000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data, libOverride: NotifyLibFor(item));
    // 1. normal archive: the marker persist fires ItemUpdated natively - the plugin
    //    must NOT add its own notification on top (no double-fire).
    Check("SW8 archive ok", env.Svc.StubItemCore(item).ok);
    Check("SW8 normal archive adds no extra notification (persist already raised it)", notify.Count == 0, notify.Count.ToString());
    // 2. purge: metadata untouched by design -> the native notification must fire once.
    Check("SW8 purge ok", env.Svc.PurgeItem(item.Id.ToString()).ok);
    Check("SW8 purge notified once with the item", notify.Count == 1 && ReferenceEquals(notify[0], item), notify.Count.ToString());
    Check("SW8 purge notified with ItemUpdateType.None", reasons.Count == 1 && reasons[0] == ItemUpdateType.None);
    // 3. refused purge (nothing archived anymore) -> nothing notified.
    Check("SW8 purge refused when not archived", !env.Svc.PurgeItem(item.Id.ToString()).ok);
    Check("SW8 refusal notified nothing", notify.Count == 1);
    // 4. unstub of a fresh archive -> notified once.
    var pth2 = BigFile(Path.Combine(data, "T2", "Movie2.mkv"), 400000);
    var item2 = MovieFile(pth2, "M2");
    var env2 = MakeEnv(item: item2, data: data, libOverride: NotifyLibFor(item2));
    notify.Clear(); reasons.Clear();
    Check("SW8 second archive ok", env2.Svc.StubItemCore(item2).ok);
    Check("SW8 second archive no extra notification", notify.Count == 0);
    Check("SW8 unstub ok", env2.Svc.UnstubItem(item2.Id.ToString()).ok);
    Check("SW8 unstub notified once", notify.Count == 1 && ReferenceEquals(notify[0], item2), notify.Count.ToString());
    // 5. idempotent re-archive (all markers already present -> nothing persisted) ->
    //    the plugin raises the native change exactly once.
    var pth3 = BigFile(Path.Combine(data, "T3", "Movie3.mkv"), 400000);
    var item3 = MovieFile(pth3, "M3");
    item3.Name = "M3" + StubService.TitleMarker;
    item3.Overview = StubService.OverviewNotice + "already notified once";
    item3.Tags = new[] { StubService.ArchiveTag };
    var env3 = MakeEnv(item: item3, data: data, libOverride: NotifyLibFor(item3));
    notify.Clear(); reasons.Clear();
    Check("SW8 idempotent archive ok", env3.Svc.StubItemCore(item3).ok);
    Check("SW8 idempotent archive notified once", notify.Count == 1 && ReferenceEquals(notify[0], item3), notify.Count.ToString());
    // 6. a failing notification never fails the operation itself.
    var pth4 = BigFile(Path.Combine(data, "T4", "Movie4.mkv"), 400000);
    var item4 = MovieFile(pth4, "M4");
    var env4 = MakeEnv(item: item4, data: data, libOverride: NotifyLibFor(item4));
    notify.Clear();
    throwOnNotify = true;
    Check("SW8 archive survives notification failure", env4.Svc.StubItemCore(item4).ok);
    Check("SW8 purge survives notification failure", env4.Svc.PurgeItem(item4.Id.ToString()).ok);
    throwOnNotify = false;
});
Test("J3 journal lockout survives restarts; operator resolve re-enables archives", () =>
{
    var data = Path.Combine(tmpRoot, "j3-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    File.WriteAllText(Path.Combine(data, "journal.json"), "{ broken");
    var pth = BigFile(Path.Combine(data, "v.mkv"), 400000);
    var item = MovieFile(pth);
    var env1 = MakeEnv(item: item, data: data); // startup: quarantine + lock
    var r1 = env1.Svc.StubItemCore(item);
    Check("J3 first run refused", !r1.ok && r1.message.Contains("Journal is corrupted"), r1.message);
    Check("J3 lock marker written", StubJournal.IsLockedOut(data));
    var env2 = MakeEnv(item: item, data: data); // "restart": fresh instance, same folder
    var r2 = env2.Svc.StubItemCore(item);
    Check("J3 lockout persists across restart", !r2.ok && r2.message.Contains("Journal is corrupted"), r2.message);
    Check("J3 file untouched", File.Exists(pth) && new FileInfo(pth).Length == 400000);
    Check("J3 resolve without a valid journal refused", !env2.Svc.ResolveJournalCorruption());
    File.WriteAllText(Path.Combine(data, "journal.json"), "[]");
    Check("J3 resolve after restore ok", env2.Svc.ResolveJournalCorruption());
    var r3 = env2.Svc.StubItemCore(item);
    Check("J3 archive works after resolve", r3.ok, r3.message);
});
Test("M16 re-request keeps markers until the provider's file verifiably lands", () =>
{
    var data = Path.Combine(tmpRoot, "m16-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        if (m == "GET" && q == "/api/v3/movie") return ArrOk("[{\"id\":7,\"movieFile\":{\"path\":\"" + pth.Replace('\\', '/') + "\"}}]");
        if (m == "GET" && q.StartsWith("/api/v3/movie/7")) return ArrOk("{\"id\":7,\"monitored\":false}");
        if (m == "PUT") return ArrOk("{\"id\":7}");
        return ArrOk("[]");
    };
    env.Svc.StubItemCore(item);
    env.Svc.PurgeItem(item.Id.ToString());
    var rc = env.Svc.Reacquire(item.Id.ToString());
    Check("M16 re-request accepted", rc.ok, rc.message);
    Check("M16 markers survive re-request", item.Name.EndsWith(" [Archived]"), item.Name);
    File.WriteAllBytes(pth, new byte[400000]); // provider delivers the real file later
    var env2 = MakeEnv(item: item, data: data);
    Check("M16 reconcile recognizes the provider restore", env2.Reg.FindByItem(item.Id.ToString()).State == "restored");
    Check("M16 markers cleared on verified restore", item.Name == "T" && !item.Overview.StartsWith(StubService.OverviewNotice), item.Name);
});
Test("P1 play-triggered restoration chain end-to-end (mocked provider)", () =>
{
    // Proves the play-triggered restoration chain end-to-end with a mocked provider:
    // firing PlaybackStart drives re-mark + targeted search, marks the title
    // re-requested (playback is not restoration), keeps markers until the real file
    // lands, and reconciles to restored on restart.
    var data = Path.Combine(tmpRoot, "p1-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var calls = new List<string>();
    var handlers = new List<EventHandler<PlaybackStartEventArgs>>();
    var env = MakeEnv(item: item, data: data,
        cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.TriggerSearchOnReacquire = true; },
        sessOverride: (m, a) =>
        {
            if (m.Name == "add_PlaybackStart") { handlers.Add((EventHandler<PlaybackStartEventArgs>)a[0]); return null; }
            return m.Name == "GetSessions" ? Activator.CreateInstance(typeof(List<>).MakeGenericType(m.ReturnType.GetGenericArguments()[0])) : null;
        });
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        var b = req.Content == null ? "" : req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        calls.Add(m + " " + q + " " + b);
        if (m == "GET" && q == "/api/v3/movie") return ArrOk("[{\"id\":7,\"movieFile\":{\"path\":\"" + pth.Replace('\\', '/') + "\"}}]");
        if (m == "GET" && q.StartsWith("/api/v3/movie/7")) return ArrOk("{\"id\":7,\"monitored\":false}");
        if (m == "PUT") return ArrOk("{\"id\":8}");
        if (m == "POST") return ArrOk("{\"id\":1}");
        return ArrOk("[]");
    };
    var s = env.Svc.StubItemCore(item);
    Check("P1 stubbed", s.ok, s.message);
    env.Svc.PurgeItem(item.Id.ToString());
    // --- fire PlaybackStart (test-side handler) ---
    int fired = 0;
    env.Sessions.PlaybackStart += (_, ev) =>
    {
        fired++;
        var ent = env.Reg.FindByItem(ev.Item?.Id.ToString());
        if (ent == null) return;
        if (ent.State == "stubbed") env.Svc.UnstubItem(ent.ItemId, true);
        else if (ent.State == "deleted") env.Svc.Reacquire(ent.ItemId);
    };
    // simulate the server raising PlaybackStart for this item
    foreach (var h in handlers) h(null, new PlaybackStartEventArgs { Item = item, MediaSourceId = "ms1" });
    Check("P1 hook fired on playback attempt", fired == 1);
    var put = calls.LastOrDefault(c => c.StartsWith("PUT")); // the re-mark PUT, not the stub-time unmonitor
    var cmd = calls.FirstOrDefault(c => c.StartsWith("POST"));
    Check("P1 play drove re-mark + targeted search", put != null && put.Contains("\"monitored\":true") && cmd != null && cmd.Contains("MoviesSearch") && cmd.Contains("\"movieIds\":[7]"), (put ?? "-") + " | " + (cmd ?? "-"));
    Check("P1 playback is NOT restoration: state re-requested", env.Reg.FindByItem(item.Id.ToString()).State == "re-requested");
    Check("P1 markers kept (no real file yet)", item.Name.EndsWith(" [Archived]"), item.Name);
    File.WriteAllBytes(pth, new byte[400000]); // provider delivers later; restart reconciles
    var env2 = MakeEnv(item: item, data: data);
    Check("P1 restore verified on reconcile, markers cleared", env2.Reg.FindByItem(item.Id.ToString()).State == "restored" && item.Name == "T", item.Name);
});

// ================= play-to-restore (RestoreOnPlayback) =================
void WaitUntil(Func<bool> cond, int ms = 8000)
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    while (!cond() && sw.ElapsedMilliseconds < ms) System.Threading.Thread.Sleep(20);
}
PlaybackStartEventArgs PlayEv(BaseItem item, Env env, Guid? uid)
{
    var ev = new PlaybackStartEventArgs { Item = item, MediaSourceId = "ms1" };
    if (uid != null)
    {
        // SessionInfo's ctor wants a session manager + logger; the hook only reads
        // UserId/UserName, so build it uninitialized exactly like Helpers.NewUser.
        var s = (SessionInfo)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(SessionInfo));
        HU.PropSet(s, "UserId", uid.Value);
        HU.PropSet(s, "UserName", env.User.Username);
        ev.Session = s;
    }
    return ev;
}
Func<MethodInfo, object[], object> SessCapture(List<EventHandler<PlaybackStartEventArgs>> handlers) =>
    (m, a) =>
    {
        if (m.Name == "add_PlaybackStart") { handlers.Add((EventHandler<PlaybackStartEventArgs>)a[0]); return null; }
        return m.Name == "GetSessions" ? Activator.CreateInstance(typeof(List<>).MakeGenericType(m.ReturnType.GetGenericArguments()[0])) : null;
    };
void FireAll(List<EventHandler<PlaybackStartEventArgs>> handlers, PlaybackStartEventArgs ev)
{
    foreach (var h in handlers) h(null, ev);
}

Test("PR1 play-to-restore OFF by default (opt-in); explicit off keeps playback inert", () =>
{
    Check("PR1 setting defaults to off (opt-in feature)", !new PluginConfiguration().RestoreOnPlayback);
    var data = Path.Combine(tmpRoot, "pr1-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var calls = new List<string>();
    var handlers = new List<EventHandler<PlaybackStartEventArgs>>();
    var env = MakeEnv(item: item, data: data,
        cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = false; },
        sessOverride: SessCapture(handlers));
    env.Svc.Sender = req => { calls.Add(req.Method + " " + req.RequestUri.PathAndQuery); return ArrOk("[]"); };
    var s = env.Svc.StubItemCore(item);
    Check("PR1 stubbed", s.ok, s.message);
    calls.Clear();
    FireAll(handlers, PlayEv(item, env, env.User.Id));
    System.Threading.Thread.Sleep(300);
    Check("PR1 zero provider calls while off", calls.Count == 0, string.Join(" | ", calls));
    Check("PR1 state untouched", env.Reg.FindByItem(item.Id.ToString()).State == "stubbed");
    Check("PR1 stub file intact", File.Exists(pth) && new FileInfo(pth).Length < 10000);
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(item, env.User.Id);
    Check("PR1 direct call refuses while off", !ok && msg.Contains("disabled"), msg);
});

Test("PR2 play on a stubbed movie drives the normal restoration workflow (re-mark + targeted search)", () =>
{
    var data = Path.Combine(tmpRoot, "pr2-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var calls = new List<string>();
    var handlers = new List<EventHandler<PlaybackStartEventArgs>>();
    var env = MakeEnv(item: item, data: data,
        cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = true; c.TriggerSearchOnUnstub = true; },
        sessOverride: SessCapture(handlers));
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q == "/api/v3/movie") return ArrOk("[{\"id\":7,\"movieFile\":{\"path\":\"" + pth.Replace('\\', '/') + "\"}}]");
        if (m == "GET" && q.StartsWith("/api/v3/movie/7")) return ArrOk("{\"id\":7,\"monitored\":false,\"path\":\"" + Path.Combine(data, "T").Replace('\\', '/') + "\"}");
        if (m == "PUT") return ArrOk("{\"id\":7}");
        if (m == "POST") return ArrOk("{\"id\":1}");
        return ArrOk("[]");
    };
    var s = env.Svc.StubItemCore(item);
    Check("PR2 stubbed", s.ok, s.message);
    Check("PR2 Radarr link recorded at archive time", env.Reg.FindByItem(item.Id.ToString()).RadarrMovieId == 7);
    calls.Clear();
    FireAll(handlers, PlayEv(item, env, env.User.Id));
    WaitUntil(() => env.Reg.FindByItem(item.Id.ToString()).State == "awaiting-restoration");
    Check("PR2 state -> awaiting-restoration", env.Reg.FindByItem(item.Id.ToString()).State == "awaiting-restoration", env.Reg.FindByItem(item.Id.ToString()).State);
    // Bounded wait: the re-mark + targeted search land on the background restore task,
    // a beat after the state flip WaitUntil above just observed.
    WaitUntil(() => calls.Any(c => c.StartsWith("PUT")) && calls.Any(c => c.StartsWith("POST")));
    var put = calls.FirstOrDefault(c => c.StartsWith("PUT"));
    Check("PR2 re-marked monitored", put != null, string.Join(" | ", calls));
    var cmd = calls.FirstOrDefault(c => c.StartsWith("POST"));
    Check("PR2 targeted search pressed", cmd != null, string.Join(" | ", calls));
    Check("PR2 placeholder removed", !File.Exists(pth));
    Check("PR2 markers stay until the real file lands", item.Name.EndsWith(" [Archived]"), item.Name);
});

Test("PR3 play on a stubbed episode drives the Sonarr side", () =>
{
    var data = Path.Combine(tmpRoot, "pr3-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var spath = Path.Combine(data, "Show", "e1.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(spath));
    WriteStub(spath, "oppr3");
    var ep = new FakeEpisode(); ep.Id = Guid.NewGuid(); ep.Name = "E1 [Archived]"; ep.Path = spath; ep.ParentIndexNumber = 1; ep.IndexNumber = 1;
    var reg = new StubRegistry(data);
    reg.Put(new StubEntry { ItemId = ep.Id.ToString(), Title = "E1", Path = spath, State = "stubbed", OpId = "oppr3", Kind = "episode", SonarrSeriesId = 7, SonarrEpisodeIds = "11", SonarrSharedFile = false, StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var calls = new List<string>();
    var handlers = new List<EventHandler<PlaybackStartEventArgs>>();
    var env = MakeEnv(item: ep, data: data, reg: reg,
        cfg: c => { c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; c.RestoreOnPlayback = true; c.TriggerSearchOnUnstub = false; },
        sessOverride: SessCapture(handlers));
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q.StartsWith("/api/v3/episode/11")) return ArrOk("{\"id\":11,\"title\":\"E1\",\"monitored\":false,\"seasonNumber\":1,\"episodeNumber\":1,\"episodeFileId\":21,\"series\":{\"id\":7,\"path\":\"" + Path.Combine(data, "Show").Replace('\\', '/') + "\"}}");
        if (m == "GET" && q.StartsWith("/api/v3/episodefile/21")) return ArrOk("{\"id\":21,\"path\":\"" + spath.Replace('\\', '/') + "\"}");
        if (m == "PUT") return ArrOk("{\"id\":11}");
        return ArrOk("[]");
    };
    FireAll(handlers, PlayEv(ep, env, env.User.Id));
    WaitUntil(() => reg.FindByItem(ep.Id.ToString()).State == "awaiting-restoration");
    Check("PR3 state -> awaiting-restoration", reg.FindByItem(ep.Id.ToString()).State == "awaiting-restoration", reg.FindByItem(ep.Id.ToString()).State);
    // Bounded wait: the re-mark lands on the background restore task, a beat after
    // the state flip WaitUntil above just observed.
    WaitUntil(() => calls.Any(c => c.StartsWith("PUT")));
    var put = calls.FirstOrDefault(c => c.StartsWith("PUT"));
    Check("PR3 episode re-marked monitored", put != null && put.StartsWith("PUT /api/v3/episode/11"), string.Join(" | ", calls));
    Check("PR3 no search when not configured for it", !calls.Any(c => c.StartsWith("POST")), string.Join(" | ", calls));
    Check("PR3 placeholder removed", !File.Exists(spath));
    Check("PR3 markers stay", ep.Name.EndsWith(" [Archived]"), ep.Name);
});

Test("PR4 duplicate play attempts never double-request (in-flight guard)", () =>
{
    var data = Path.Combine(tmpRoot, "pr4-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var calls = new List<string>();
    var handlers = new List<EventHandler<PlaybackStartEventArgs>>();
    var gate = new System.Threading.ManualResetEventSlim(false);
    var env = MakeEnv(item: item, data: data,
        cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = true; },
        sessOverride: SessCapture(handlers));
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q == "/api/v3/movie") return ArrOk("[{\"id\":7,\"movieFile\":{\"path\":\"" + pth.Replace('\\', '/') + "\"}}]");
        if (m == "GET" && q.StartsWith("/api/v3/movie/7")) { gate.Wait(5000); return ArrOk("{\"id\":7,\"monitored\":false,\"path\":\"" + Path.Combine(data, "T").Replace('\\', '/') + "\"}"); }
        if (m == "PUT") return ArrOk("{\"id\":7}");
        return ArrOk("[]");
    };
    var s = env.Svc.StubItemCore(item);
    Check("PR4 stubbed", s.ok, s.message);
    calls.Clear();
    var ev = PlayEv(item, env, env.User.Id);
    FireAll(handlers, ev);          // first play: TryAdd wins, task blocks on the gate
    FireAll(handlers, ev);          // second play while in flight: must be a no-op
    FireAll(handlers, ev);          // third: same
    System.Threading.Thread.Sleep(200);
    Check("PR4 verify called exactly once while in flight", calls.Count(c => c == "GET /api/v3/movie/7") == 1, string.Join(" | ", calls));
    gate.Set();
    WaitUntil(() => env.Reg.FindByItem(item.Id.ToString()).State == "awaiting-restoration");
    // The re-mark PUT lands AFTER the state commit - wait for it, never race it.
    WaitUntil(() => calls.Any(c => c.StartsWith("PUT")));
    Check("PR4 single re-mark after release", calls.Count(c => c.StartsWith("PUT")) == 1, string.Join(" | ", calls));
    Check("PR4 state awaiting-restoration", env.Reg.FindByItem(item.Id.ToString()).State == "awaiting-restoration");
});

Test("PR5 unmanaged videos and provider-less kinds stay untouched", () =>
{
    var data = Path.Combine(tmpRoot, "pr5-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var calls = new List<string>();
    var handlers = new List<EventHandler<PlaybackStartEventArgs>>();
    var mv = MovieFile(BigFile(Path.Combine(data, "m.mkv"), 400000));
    // a stubbed generic video has no restoration provider at all - build it up front so
    // the library proxy can serve BOTH items (the access check needs the user-scoped lookup)
    var vpath = Path.Combine(data, "v.mkv"); WriteStub(vpath, "oppr5v");
    var vItem = new FakeMovie { Id = Guid.NewGuid(), Name = "V", Path = vpath };
    var env = MakeEnv(item: mv, data: data, cfg: c => { c.RestoreOnPlayback = true; }, sessOverride: SessCapture(handlers),
        libOverride: (m, a) =>
        {
            if (m.Name == "GetItemList") return new List<BaseItem> { mv, vItem };
            if (m.Name == "GetItemById") return a[0] is Guid g && g == mv.Id ? mv : (a[0] is Guid g2 && g2 == vItem.Id ? vItem : null);
            return null;
        });
    env.Svc.Sender = req => { calls.Add(req.Method + " " + req.RequestUri.PathAndQuery); return ArrOk("[]"); };
    var (okA, msgA) = env.Svc.RequestRestorationOnPlayback(mv, env.User.Id);
    Check("PR5 unmanaged -> not archived, untouched", !okA && msgA.Contains("not an archived title"), msgA);
    FireAll(handlers, PlayEv(mv, env, env.User.Id));
    System.Threading.Thread.Sleep(200);
    Check("PR5 unmanaged playback -> zero provider calls", calls.Count == 0, string.Join(" | ", calls));
    var reg = env.Reg;
    reg.Put(new StubEntry { ItemId = vItem.Id.ToString(), Title = "V", Path = vpath, State = "stubbed", OpId = "oppr5v", Kind = "video", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var vid = vItem.Id.ToString();
    var (okB, msgB) = env.Svc.RequestRestorationOnPlayback(vItem, env.User.Id);
    Check("PR5 video kind refused - no provider", !okB && msgB.Contains("no restoration provider"), msgB);
    Check("PR5 video stub intact", File.Exists(vpath) && reg.FindByItem(vid).State == "stubbed");
});

Test("PR6 stub without a verified provider match stays archived", () =>
{
    var data = Path.Combine(tmpRoot, "pr6-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var p6 = Path.Combine(data, "M", "m.mkv"); Directory.CreateDirectory(Path.GetDirectoryName(p6));
    WriteStub(p6, "oppr6");
    var reg = new StubRegistry(data);
    var id6 = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = id6, Title = "M", Path = p6, State = "stubbed", OpId = "oppr6", Kind = "movie", StubbedAt = DateTime.UtcNow.ToString("o") }); // NO RadarrMovieId
    reg.Save();
    var item = new FakeMovie { Id = Guid.Parse(id6), Name = "M [Archived]", Path = p6 };
    var calls = new List<string>();
    var env = MakeEnv(item: item, data: data, reg: reg, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = true; });
    env.Svc.Sender = req => { calls.Add(req.Method + " " + req.RequestUri.PathAndQuery); return ArrOk("[]"); }; // no movie matches the path
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(item, env.User.Id);
    Check("PR6 unverified match -> refusal", !ok && msg.Contains("no verified Radarr match"), msg);
    Check("PR6 stub stays, no provider writes", reg.FindByItem(id6).State == "stubbed" && File.Exists(p6) && !calls.Any(c => c.StartsWith("PUT") || c.StartsWith("POST")), string.Join(" | ", calls));
});

Test("PR7 provider failure keeps the stub archived (retry later)", () =>
{
    var data = Path.Combine(tmpRoot, "pr7-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var p7 = Path.Combine(data, "m.mkv"); WriteStub(p7, "oppr7");
    var reg = new StubRegistry(data);
    var id7 = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = id7, Title = "M", Path = p7, State = "stubbed", OpId = "oppr7", Kind = "movie", RadarrMovieId = 7, StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var item = new FakeMovie { Id = Guid.Parse(id7), Name = "M [Archived]", Path = p7 };
    var calls = new List<string>();
    var env = MakeEnv(item: item, data: data, reg: reg, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = true; });
    env.Svc.Sender = req =>
    {
        calls.Add(req.Method + " " + req.RequestUri.PathAndQuery);
        return req.RequestUri.PathAndQuery.StartsWith("/api/v3/movie/7")
            ? new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
            : ArrOk("[]");
    };
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(item, env.User.Id);
    Check("PR7 unreachable provider -> refusal, not success", !ok && msg.Contains("unreachable"), msg);
    Check("PR7 stub intact, state stubbed", reg.FindByItem(id7).State == "stubbed" && File.Exists(p7));
    Check("PR7 no provider writes", !calls.Any(c => c.StartsWith("PUT") || c.StartsWith("POST")), string.Join(" | ", calls));
});

Test("PR8 real file already back at the path -> reconcile, never re-request", () =>
{
    var data = Path.Combine(tmpRoot, "pr8-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var p8 = Path.Combine(data, "m.mkv");
    WriteStub(p8, "oppr8"); // archived first...
    var reg = new StubRegistry(data);
    var id8 = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = id8, Title = "M", Path = p8, State = "stubbed", OpId = "oppr8", Kind = "movie", RadarrMovieId = 7, StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var item = new FakeMovie { Id = Guid.Parse(id8), Name = "M [Archived]", Path = p8, Overview = StubService.OverviewNotice + " history" };
    var calls = new List<string>();
    var env = MakeEnv(item: item, data: data, reg: reg, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = true; });
    env.Svc.Sender = req => { calls.Add(req.Method + " " + req.RequestUri.PathAndQuery); return ArrOk(req.RequestUri.PathAndQuery.StartsWith("/api/v3/movie/7") ? "{\"id\":7,\"monitored\":false}" : "[]"); };
    File.WriteAllBytes(p8, new byte[200000]); // ... provider delivers the real file AFTER the service is up
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(item, env.User.Id);
    Check("PR8 verified restoration", ok && msg.Contains("already at the path"), msg);
    Check("PR8 state restored, markers cleared", reg.FindByItem(id8).State == "restored" && item.Name == "M" && !item.Overview.StartsWith(StubService.OverviewNotice), item.Name);
    Check("PR8 no redundant provider request", !calls.Any(c => c.StartsWith("PUT") || c.StartsWith("POST")), string.Join(" | ", calls));
});

Test("PR9 playback without an attributable session touches nothing", () =>
{
    var data = Path.Combine(tmpRoot, "pr9-" + Guid.NewGuid().ToString("N"));
    var p9 = BigFile(Path.Combine(data, "m.mkv"), 400000);
    var item = MovieFile(p9);
    var calls = new List<string>();
    var handlers = new List<EventHandler<PlaybackStartEventArgs>>();
    var env = MakeEnv(item: item, data: data, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = true; }, sessOverride: SessCapture(handlers));
    env.Svc.Sender = req => { calls.Add(req.Method + " " + req.RequestUri.PathAndQuery); return ArrOk("[]"); };
    var s = env.Svc.StubItemCore(item);
    Check("PR9 stubbed", s.ok, s.message);
    calls.Clear();
    FireAll(handlers, PlayEv(item, env, null));                       // no session at all
    FireAll(handlers, PlayEv(item, env, Guid.Empty));                 // empty user
    System.Threading.Thread.Sleep(300);
    Check("PR9 zero provider calls without a session user", calls.Count == 0, string.Join(" | ", calls));
    Check("PR9 archive untouched", env.Reg.FindByItem(item.Id.ToString()).State == "stubbed" && File.Exists(p9));
});

Test("PR10 background Reconcile running concurrently with a play restore never clashes", () =>
{
    var data = Path.Combine(tmpRoot, "pr10-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var calls = new List<string>();
    var handlers = new List<EventHandler<PlaybackStartEventArgs>>();
    var gate = new System.Threading.ManualResetEventSlim(false);
    var env = MakeEnv(item: item, data: data,
        cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = true; },
        sessOverride: SessCapture(handlers));
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q == "/api/v3/movie") return ArrOk("[{\"id\":7,\"movieFile\":{\"path\":\"" + pth.Replace('\\', '/') + "\"}}]");
        if (m == "GET" && q.StartsWith("/api/v3/movie/7")) { gate.Wait(5000); return ArrOk("{\"id\":7,\"path\":\"" + Path.Combine(data, "T").Replace('\\', '/') + "\"}"); }
        if (m == "PUT") return ArrOk("{\"id\":7}");
        return ArrOk("[]");
    };
    var s = env.Svc.StubItemCore(item);
    Check("PR10 stubbed", s.ok, s.message);
    FireAll(handlers, PlayEv(item, env, env.User.Id));   // restore task blocks on the gate
    System.Threading.Thread.Sleep(150);
    bool reconcileThrew = false;
    try { env.Svc.Reconcile(); } catch { reconcileThrew = true; }
    Check("PR10 Reconcile during in-flight restore does not throw", !reconcileThrew);
    Check("PR10 state still stubbed mid-restore", env.Reg.FindByItem(item.Id.ToString()).State == "stubbed", env.Reg.FindByItem(item.Id.ToString()).State);
    gate.Set();
    WaitUntil(() => env.Reg.FindByItem(item.Id.ToString()).State == "awaiting-restoration");
    Check("PR10 restore completes after reconcile", env.Reg.FindByItem(item.Id.ToString()).State == "awaiting-restoration");
});

Test("PR11 play on a tombstoned (deleted) title re-requests instead of unstubbing", () =>
{
    var data = Path.Combine(tmpRoot, "pr11-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var calls = new List<string>();
    var handlers = new List<EventHandler<PlaybackStartEventArgs>>();
    var env = MakeEnv(item: item, data: data,
        cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = true; },
        sessOverride: SessCapture(handlers));
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q == "/api/v3/movie") return ArrOk("[{\"id\":7,\"movieFile\":{\"path\":\"" + pth.Replace('\\', '/') + "\"}}]");
        if (m == "GET" && q.StartsWith("/api/v3/movie/7")) return ArrOk("{\"id\":7,\"monitored\":false}");
        if (m == "PUT") return ArrOk("{\"id\":7}");
        return ArrOk("[]");
    };
    var s = env.Svc.StubItemCore(item);
    var pr = env.Svc.PurgeItem(item.Id.ToString());
    Check("PR11 stubbed then purged", s.ok && pr.ok, s.message + " / " + pr.message);
    Check("PR11 state deleted", env.Reg.FindByItem(item.Id.ToString()).State == "deleted", env.Reg.FindByItem(item.Id.ToString()).State);
    calls.Clear();
    FireAll(handlers, PlayEv(item, env, env.User.Id));
    WaitUntil(() => env.Reg.FindByItem(item.Id.ToString()).State == "re-requested");
    Check("PR11 state -> re-requested", env.Reg.FindByItem(item.Id.ToString()).State == "re-requested");
    Check("PR11 provider re-marked", calls.Any(c => c.StartsWith("PUT")), string.Join(" | ", calls));
    Check("PR11 no unstub happened (nothing to unstub)", !calls.Any(c => c.Contains("unstub")), string.Join(" | ", calls));
});

Test("PR12 config page + plugin surface expose the new setting", () =>
{
    string html = FindConfigPage();
    Check("PR12 configPage located", html != null);
    html ??= "";
    Check("PR12 checkbox present", html.Contains("id=\"RestoreOnPlayback\"") && html.Contains("name=\"RestoreOnPlayback\""));
    Check("PR12 wording explains play-to-restore", html.Contains("Request restoration when playing archived videos"));
});

Test("PR13 play never removes the placeholder when config prevents automatic reacquisition", () =>
{
    var data = Path.Combine(tmpRoot, "pr13-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var p13 = Path.Combine(data, "m.mkv"); WriteStub(p13, "oppr13");
    var reg = new StubRegistry(data);
    var id13 = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = id13, Title = "M", Path = p13, State = "stubbed", OpId = "oppr13", Kind = "movie", RadarrMovieId = 7, StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var item = new FakeMovie { Id = Guid.Parse(id13), Name = "M [Archived]", Path = p13 };
    var calls = new List<string>();
    var env = MakeEnv(item: item, data: data, reg: reg,
        cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = true; c.RemonitorOnUnstub = false; });
    env.Svc.Sender = req => { calls.Add(req.Method + " " + req.RequestUri.PathAndQuery); return ArrOk("{\"id\":7}"); };
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(item, env.User.Id);
    Check("PR13 refused - config prevents reacquisition", !ok && msg.Contains("prevents automatic reacquisition"), msg);
    Check("PR13 stub intact, state stubbed", File.Exists(p13) && reg.FindByItem(id13).State == "stubbed");
    Check("PR13 zero provider calls", calls.Count == 0, string.Join(" | ", calls));
});

Test("PR14 provider media identity is verified, not just id existence (movie)", () =>
{
    var data = Path.Combine(tmpRoot, "pr14-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(data, "T"));
    var p14 = Path.Combine(data, "T", "T.mkv"); WriteStub(p14, "oppr14");
    var reg = new StubRegistry(data);
    var id14 = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = id14, Title = "M", Path = p14, State = "stubbed", OpId = "oppr14", Kind = "movie", RadarrMovieId = 7, StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var item = new FakeMovie { Id = Guid.Parse(id14), Name = "M [Archived]", Path = p14 };
    var calls = new List<string>();
    var moved = true;
    var env = MakeEnv(item: item, data: data, reg: reg,
        cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = true; });
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q.StartsWith("/api/v3/movie/7"))
            return ArrOk(moved
                ? "{\"id\":7,\"monitored\":false,\"path\":\"C:/elsewhere\",\"movieFile\":{\"path\":\"C:/elsewhere/other.mkv\"}}"
                : "{\"id\":7,\"monitored\":false,\"path\":\"" + Path.Combine(data, "T").Replace('\\', '/') + "\"}");
        if (m == "PUT") return ArrOk("{\"id\":7}");
        return ArrOk("[]");
    };
    var (ok1, msg1) = env.Svc.RequestRestorationOnPlayback(item, env.User.Id);
    Check("PR14 moved movie -> identity refusal", !ok1 && msg1.Contains("no longer matches"), msg1);
    Check("PR14 stub intact after refusal", File.Exists(p14) && reg.FindByItem(id14).State == "stubbed" && !calls.Any(c => c.StartsWith("PUT")));
    moved = false; // same id, now verifiably the archived media
    var (ok2, msg2) = env.Svc.RequestRestorationOnPlayback(item, env.User.Id);
    WaitUntil(() => reg.FindByItem(id14).State == "awaiting-restoration");
    Check("PR14 identity confirmed -> workflow runs", ok2 && reg.FindByItem(id14).State == "awaiting-restoration", msg2);
    Check("PR14 re-mark pressed", calls.Any(c => c.StartsWith("PUT")), string.Join(" | ", calls));
});

Test("PR15 episode identity is verified against series/path, not just id (sonarr)", () =>
{
    var data = Path.Combine(tmpRoot, "pr15-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(data, "Show"));
    var sp15 = Path.Combine(data, "Show", "e1.mkv"); WriteStub(sp15, "oppr15");
    var reg = new StubRegistry(data);
    var id15 = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = id15, Title = "E1", Path = sp15, State = "stubbed", OpId = "oppr15", Kind = "episode", SonarrSeriesId = 7, SonarrEpisodeIds = "11", SonarrSharedFile = false, StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var ep = new FakeEpisode { Id = Guid.Parse(id15), Name = "E1 [Archived]", Path = sp15, ParentIndexNumber = 1, IndexNumber = 1 };
    var calls = new List<string>();
    var wrongSeries = true;
    var env = MakeEnv(item: ep, data: data, reg: reg,
        cfg: c => { c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; c.RestoreOnPlayback = true; });
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q.StartsWith("/api/v3/episode/11"))
            return ArrOk(wrongSeries
                ? "{\"id\":11,\"monitored\":false,\"series\":{\"id\":99,\"path\":\"C:/other\"}}"
                : "{\"id\":11,\"monitored\":false,\"episodeNumber\":1,\"episodeFileId\":21,\"series\":{\"id\":7,\"path\":\"" + Path.Combine(data, "Show").Replace('\\', '/') + "\"}}");
        if (m == "GET" && q.StartsWith("/api/v3/episodefile/21")) return ArrOk("{\"id\":21,\"path\":\"" + sp15.Replace('\\', '/') + "\"}");
        if (m == "PUT") return ArrOk("{\"id\":11}");
        return ArrOk("[]");
    };
    var (ok1, msg1) = env.Svc.RequestRestorationOnPlayback(ep, env.User.Id);
    Check("PR15 wrong series -> identity refusal", !ok1 && msg1.Contains("no longer matches"), msg1);
    Check("PR15 stub intact after refusal", File.Exists(sp15) && reg.FindByItem(id15).State == "stubbed" && !calls.Any(c => c.StartsWith("PUT")));
    wrongSeries = false;
    var (ok2, msg2) = env.Svc.RequestRestorationOnPlayback(ep, env.User.Id);
    WaitUntil(() => reg.FindByItem(id15).State == "awaiting-restoration");
    Check("PR15 series confirmed -> workflow runs", ok2 && reg.FindByItem(id15).State == "awaiting-restoration", msg2);
    Check("PR15 episode re-mark pressed", calls.Any(c => c.StartsWith("PUT /api/v3/episode/11")), string.Join(" | ", calls));
});

Test("PR16 playback user without item access touches nothing (native user-scoped lookup)", () =>
{
    var data = Path.Combine(tmpRoot, "pr16-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var p16 = Path.Combine(data, "m.mkv"); WriteStub(p16, "oppr16");
    var reg = new StubRegistry(data);
    var id16 = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = id16, Title = "M", Path = p16, State = "stubbed", OpId = "oppr16", Kind = "movie", RadarrMovieId = 7, StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var item = new FakeMovie { Id = Guid.Parse(id16), Name = "M [Archived]", Path = p16 };
    var calls = new List<string>();
    // sees=false: the user-scoped GetItemById returns null - exactly what Jellyfin does
    // for an item the user cannot see (LibraryController authorization pattern).
    var env = MakeEnv(item: item, data: data, reg: reg, sees: _ => false,
        cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = true; });
    env.Svc.Sender = req => { calls.Add(req.Method + " " + req.RequestUri.PathAndQuery); return ArrOk("{\"id\":7}"); };
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(item, env.User.Id);
    Check("PR16 no-access user refused", !ok && msg.Contains("no access"), msg);
    Check("PR16 stub intact, zero calls", File.Exists(p16) && reg.FindByItem(id16).State == "stubbed" && calls.Count == 0, string.Join(" | ", calls));
});

Test("PR17 placeholder removed but provider failed is reported PARTIAL, never success", () =>
{
    var data = Path.Combine(tmpRoot, "pr17-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(data, "T"));
    var p17 = Path.Combine(data, "T", "T.mkv"); WriteStub(p17, "oppr17");
    var reg = new StubRegistry(data);
    var id17 = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = id17, Title = "M", Path = p17, State = "stubbed", OpId = "oppr17", Kind = "movie", RadarrMovieId = 7, StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var item = new FakeMovie { Id = Guid.Parse(id17), Name = "M [Archived]", Path = p17 };
    var env = MakeEnv(item: item, data: data, reg: reg,
        cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = true; c.TriggerSearchOnUnstub = true; });
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        if (m == "GET" && q.StartsWith("/api/v3/movie/7")) return ArrOk("{\"id\":7,\"monitored\":false,\"path\":\"" + Path.Combine(data, "T").Replace('\\', '/') + "\"}");
        if (m == "PUT") return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError);
        return ArrOk("[]");
    };
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(item, env.User.Id);
    Check("PR17 reported PARTIAL, not success", !ok && msg.StartsWith("PARTIAL") && msg.Contains("Unarchive"), msg);
    Check("PR17 placeholder gone + awaiting (retry path live)", !File.Exists(p17) && reg.FindByItem(id17).State == "awaiting-restoration");
    Check("PR17 markers stay for the retry", item.Name.EndsWith(" [Archived]"), item.Name);
});

Test("PR18 archive notice carries the fixed play sentence; it strips on restore even when the option is off by then", () =>
{
    var data = Path.Combine(tmpRoot, "pr18-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data, cfg: c => { c.RestoreOnPlayback = true; c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        if (m == "GET" && q == "/api/v3/movie")
            return ArrOk("[{\"id\":8,\"path\":\"" + Path.Combine(data, "T").Replace('\\', '/') + "\",\"movieFile\":{\"path\":\"" + Path.Combine(data, "T", "T.mkv").Replace('\\', '/') + "\"}}]");
        return ArrOk("[]");
    };
    var s = env.Svc.StubItemCore(item);
    Check("PR18 stubbed", s.ok, s.message);
    Check("PR18 notice includes the fixed play sentence", item.Overview.StartsWith(StubService.OverviewNotice + StubService.PlayRestoreNotice), item.Overview.Substring(0, Math.Min(90, item.Overview.Length)));
    File.WriteAllBytes(pth, new byte[200000]); // real file lands later...
    var env2 = MakeEnv(item: item, data: data, cfg: c => { c.RestoreOnPlayback = false; }); // ... option off by restore time
    Check("PR18 restored on reconcile", env2.Reg.FindByItem(item.Id.ToString()).State == "restored");
    Check("PR18 sentence stripped even with the option off by restore time, user text intact", item.Name == "T" && item.Overview == "", item.Name + " | " + item.Overview);
    var data2 = Path.Combine(tmpRoot, "pr18b-" + Guid.NewGuid().ToString("N"));
    var item2 = MovieFile(BigFile(Path.Combine(data2, "T", "T.mkv"), 400000), "T2");
    var env3 = MakeEnv(item: item2, data: data2, cfg: c => { c.RestoreOnPlayback = false; });
    env3.Svc.StubItemCore(item2);
    Check("PR18 plain notice when option off", item2.Overview == StubService.OverviewNotice, item2.Overview.Substring(0, Math.Min(90, item2.Overview.Length)));
});

Test("PR19 cold start: PlaybackStart subscribed at host startup - no dashboard/API touch first", () =>
{
    // Replicates host startup exactly: Plugin.Instance null (the registry folder comes from
    // IApplicationPaths, as on a real host), real ServiceCollection, the registrator's wiring,
    // then the warmup hosted service.
    // Only AFTER that does anything resembling a request happen.
    typeof(Plugin).GetField("<Instance>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static).SetValue(null, null);
    var data = Path.Combine(tmpRoot, "pr19-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(data, "T"));
    var pth = Path.Combine(data, "T", "T.mkv"); WriteStub(pth, "oppr19");
    var id19 = Guid.NewGuid().ToString();
    var item = new FakeMovie { Id = Guid.Parse(id19), Name = "M", Path = pth };
    var handlers = new List<EventHandler<PlaybackStartEventArgs>>();
    var calls = new List<string>();
    var u19 = HU.NewUser();
    var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
    services.AddSingleton(typeof(ILibraryManager), MakeProxy(typeof(ILibraryManager), (m, a) =>
    {
        if (m.Name == "GetItemList") return new List<BaseItem> { item };
        if (m.Name == "GetItemById") return a[0] is Guid g && g == item.Id ? item : null;
        return null;
    }));
    services.AddSingleton(typeof(IUserDataManager), MakeProxy(typeof(IUserDataManager), (m, a) => m.Name == "GetUserData" ? NewUserData(true) : null));
    services.AddSingleton(typeof(IUserManager), MakeProxy(typeof(IUserManager), (m, a) =>
        m.Name == "GetUserById" ? (a[0].Equals(u19.Id) ? u19 : null)
        : m.Name == "GetUsers" ? new List<User> { u19 } : null));
    services.AddSingleton(typeof(ISessionManager), MakeProxy(typeof(ISessionManager), SessCapture(handlers)));
    services.AddSingleton(LoggerFor<StubService>());
    var host = (MediaBrowser.Controller.IServerApplicationHost)MakeProxy(typeof(MediaBrowser.Controller.IServerApplicationHost), (m, a) => null);
    // The registry folder is resolved from IApplicationPaths at first use (never
    // from the install dir) - give the harness a paths fake rooted at the disposable data dir.
    services.AddSingleton(typeof(MediaBrowser.Common.Configuration.IApplicationPaths), MakeProxy(typeof(MediaBrowser.Common.Configuration.IApplicationPaths), (m, a) => m.Name == "get_PluginsPath" ? data : null));
    new PluginServiceRegistrator().RegisterServices(services, host);
    UseConfig(c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.RestoreOnPlayback = true; }); // as persisted in the config XML
    var sp = services.BuildServiceProvider();
    var reg19 = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<StubRegistry>(sp);
    reg19.Put(new StubEntry { ItemId = id19, Title = "M", Path = pth, State = "stubbed", OpId = "oppr19", Kind = "movie", RadarrMovieId = 7, StubbedAt = DateTime.UtcNow.ToString("o") });
    reg19.Save();
    var warms = sp.GetServices<Microsoft.Extensions.Hosting.IHostedService>().ToList();
    Check("PR19 warmup hosted service registered", warms.Count == 1);
    warms[0].StartAsync(System.Threading.CancellationToken.None).GetAwaiter().GetResult();
    Check("PR19 subscribed at startup with zero requests served", handlers.Count == 1);
    var svc = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<StubService>(sp);
    svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q.StartsWith("/api/v3/movie/7")) return ArrOk("{\"id\":7,\"monitored\":false,\"path\":\"" + Path.Combine(data, "T").Replace('\\', '/') + "\"}");
        if (m == "PUT") return ArrOk("{\"id\":7}");
        return ArrOk("[]");
    };
    var ev = new PlaybackStartEventArgs { Item = item, MediaSourceId = "ms1" };
    var sess = (SessionInfo)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(SessionInfo));
    HU.PropSet(sess, "UserId", u19.Id);
    HU.PropSet(sess, "UserName", u19.Username);
    ev.Session = sess;
    foreach (var h in handlers) h(null, ev);
    WaitUntil(() => reg19.FindByItem(id19).State == "awaiting-restoration");
    Check("PR19 cold playback drove restoration without any dashboard", reg19.FindByItem(id19).State == "awaiting-restoration", reg19.FindByItem(id19).State);
    // The provider chain is asynchronous relative to the state flip (sibling restore
    // tests use the same bounded wait): wait for the PUT instead of assuming it.
    WaitUntil(() => calls.Any(c => c.StartsWith("PUT")));
    Check("PR19 provider chain ran from cold start", calls.Any(c => c.StartsWith("PUT")), string.Join(" | ", calls));
    UseConfig(); // sane static state for the tests that follow
});

// ================= plug-and-play defaults =================

Test("PR20 fresh-install defaults: targeted searches on, play-to-restore opt-in, scope and auto-archival deliberate", () =>
{
    var d = new PluginConfiguration();
    Check("PR20 play-to-restore OFF by default (opt-in: destructive-adjacent, any user can trigger)", !d.RestoreOnPlayback);
    Check("PR20 targeted searches on", d.TriggerSearchOnUnstub && d.TriggerSearchOnReacquire);
    Check("PR20 unmonitor/remonitor on", d.UnmonitorOnStub && d.RemonitorOnUnstub);
    Check("PR20 archive-on-delete on", d.StubOnDelete);
    Check("PR20 watched gate OFF by default (watched AND unwatched archive)", !d.RequireWatched);
    Check("PR20 auto-archival stays disabled", d.AutoStubDaysOld == 0);
    Check("PR20 every library covered by default", d.UseLibrarySelection && d.EnabledLibraryIds == "" && d.ExcludedLibraryIds == "");
    Check("PR20 legacy per-kind toggles stay off (unused while library coverage is on)", !d.StubEpisodes && !d.StubOtherVideo);
    Check("PR20 marker template non-empty", !string.IsNullOrWhiteSpace(d.MarkerTemplate));
});

Test("PR21 upgrade keeps saved administrator preferences; missing keys take the new defaults", () =>
{
    var ser = new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration));
    // An older dashboard save: TriggerSearchOnReacquire stored false (an explicit or
    // then-default value - either way SAVED, so it must survive), keys that did not
    // exist back then are absent and must pick up the defaults.
    var old = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
        "<PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\n" +
        "  <StubSizeBytes>3000</StubSizeBytes>\n  <RequireWatched>true</RequireWatched>\n" +
        "  <AutoStubDaysOld>7</AutoStubDaysOld>\n  <StubOnDelete>true</StubOnDelete>\n" +
        "  <RadarrUrl>http://radarr.local:7878</RadarrUrl>\n  <RadarrApiKey>k</RadarrApiKey>\n" +
        "  <UnmonitorOnStub>true</UnmonitorOnStub>\n  <RemonitorOnUnstub>true</RemonitorOnUnstub>\n" +
        "  <TriggerSearchOnReacquire>false</TriggerSearchOnReacquire>\n" +
        "  <MarkerTemplate>T</MarkerTemplate>\n</PluginConfiguration>";
    var c1 = (PluginConfiguration)ser.Deserialize(new System.IO.StringReader(old));
    Check("PR21 saved false kept (no silent re-enable)", !c1.TriggerSearchOnReacquire);
    Check("PR21 keys absent back then get the new defaults (play-to-restore now off)", !c1.RestoreOnPlayback && c1.TriggerSearchOnUnstub);
    // a config that SAVED true keeps true across the flip (existing configs keep their setting)
    var on = old.Replace("<TriggerSearchOnReacquire>false</TriggerSearchOnReacquire>",
        "<TriggerSearchOnReacquire>false</TriggerSearchOnReacquire>\n  <RestoreOnPlayback>true</RestoreOnPlayback>");
    var c3 = (PluginConfiguration)ser.Deserialize(new System.IO.StringReader(on));
    Check("PR21 explicit true kept (upgrade does not flip a saved setting)", c3.RestoreOnPlayback);
    Check("PR21 saved values kept", c1.RadarrUrl == "http://radarr.local:7878" && c1.AutoStubDaysOld == 7 && c1.UnmonitorOnStub && c1.RemonitorOnUnstub && c1.StubSizeBytes == 3000);
    Check("PR21 saved watched gate kept", c1.RequireWatched);
    // an admin who deliberately turned play-to-restore off keeps it off
    var off = old.Replace("<TriggerSearchOnReacquire>false</TriggerSearchOnReacquire>",
        "<TriggerSearchOnReacquire>false</TriggerSearchOnReacquire>\n  <RestoreOnPlayback>false</RestoreOnPlayback>");
    var c2 = (PluginConfiguration)ser.Deserialize(new System.IO.StringReader(off));
    Check("PR21 explicit false kept", !c2.RestoreOnPlayback && !c2.TriggerSearchOnReacquire);
});

Test("PR22 config page: provider connection is a first-class, plainly explained section", () =>
{
    string html = FindConfigPage();
    html ??= "";
    Check("PR22 play-to-restore checkbox wording kept", html.Contains("Request restoration when playing archived videos"));
    Check("PR22 provider section promoted (not buried)", html.Contains("Connect your provider") && !html.Contains("Restoration integration (optional)"));
    Check("PR22 states the defaults (play-to-restore opt-in + multi-user caveat)", html.Contains("off by default - opt in") && html.Contains("ANY user who can play"));
    Check("PR22 API key guidance", html.Contains("Settings") && html.Contains("General") && html.Contains("API key"));
    Check("PR22 unmanaged explained", html.Contains("unmanaged"));
});

// ================= all-library defaults, exclusions, honest wording =================

Test("PR23 all-library coverage: later libraries auto-join; exclusions opt out; saved allow-lists stay exact", () =>
{
    var data = Path.Combine(tmpRoot, "pr23-" + Guid.NewGuid().ToString("N"));
    var libA = Path.Combine(data, "Movies"); var libB = Path.Combine(data, "Kids"); // library names are irrelevant
    Directory.CreateDirectory(libA); Directory.CreateDirectory(libB);
    var idA = Guid.NewGuid().ToString(); var idB = Guid.NewGuid().ToString();
    Env Make2(BaseItem it, Action<PluginConfiguration> cfg = null) => MakeEnv(item: it, data: data, cfg: cfg, libOverride: (m, a) =>
        m.Name == "GetVirtualFolders" ? (object)new List<MediaBrowser.Model.Entities.VirtualFolderInfo>
        {
            new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = idA, Locations = new[] { libA } },
            new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = idB, Locations = new[] { libB } } // "created later"
        }
        : m.Name == "GetItemList" ? new List<BaseItem> { it }
        : m.Name == "GetItemById" && a.Length > 0 && a[0] is Guid g && g == it.Id ? it : null);
    // 1. default coverage: a movie AND a generic video in the later library are archived (any media type)
    var mvB = MovieFile(BigFile(Path.Combine(libB, "b.mkv"), 400000));
    Check("PR23 default: later-library movie covered", Make2(mvB).Svc.StubItemCore(mvB).ok);
    var vidB = new FakeVideo(); vidB.Id = Guid.NewGuid(); vidB.Name = "Home video";
    vidB.Path = BigFile(Path.Combine(libB, "hv.mkv"), 400000);
    Check("PR23 default: later-library generic video covered", Make2(vidB).Svc.StubItemCore(vidB).ok);
    // 2. exclusion: individual libraries opt out; delete there stays a normal Jellyfin delete
    var mvB2 = MovieFile(BigFile(Path.Combine(libB, "b2.mkv"), 400000));
    var eEx = Make2(mvB2, c => c.ExcludedLibraryIds = idB);
    var httpB = MakeHttpContext(eEx.Svc, "/Items/" + mvB2.Id, "DELETE", userId: eEx.User.Id);
    Check("PR23 excluded: filter falls through (normal delete)", Evaluate(eEx.Svc, httpB, mvB2.Id.ToString()).Kind == "NotApplicable");
    var rx = eEx.Svc.StubItemCore(mvB2);
    Check("PR23 excluded: core refuses, file intact", !rx.ok && rx.message.Contains("scope policy") && File.Exists(mvB2.Path), rx.message);
    var mvA2 = MovieFile(BigFile(Path.Combine(libA, "a2.mkv"), 400000));
    var eEx2 = Make2(mvA2, c => c.ExcludedLibraryIds = idB);
    Check("PR23 excluded: other libraries still covered", eEx2.Svc.StubItemCore(mvA2).ok);
    // 3. an explicit saved allow-list stays exact: it does NOT auto-include the later library
    var mvB3 = MovieFile(BigFile(Path.Combine(libB, "b3.mkv"), 400000));
    var eAl = Make2(mvB3, c => c.EnabledLibraryIds = idA);
    var httpB3 = MakeHttpContext(eAl.Svc, "/Items/" + mvB3.Id, "DELETE", userId: eAl.User.Id);
    Check("PR23 allow-list: later library NOT included", Evaluate(eAl.Svc, httpB3, mvB3.Id.ToString()).Kind == "NotApplicable");
    var mvA3 = MovieFile(BigFile(Path.Combine(libA, "a3.mkv"), 400000));
    var eAl2 = Make2(mvA3, c => c.EnabledLibraryIds = idA);
    var httpA3 = MakeHttpContext(eAl2.Svc, "/Items/" + mvA3.Id, "DELETE", userId: eAl2.User.Id);
    Check("PR23 allow-list: listed library covered", Evaluate(eAl2.Svc, httpA3, mvA3.Id.ToString()).Kind == "Stub");
});

Test("PR24 upgrade: saved library preferences survive; older configs get the new all-library defaults", () =>
{
    var ser = new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration));
    var pre = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
        "<PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\n" +
        "  <StubOnDelete>true</StubOnDelete>\n  <RequireWatched>true</RequireWatched>\n  <AutoStubDaysOld>0</AutoStubDaysOld>\n</PluginConfiguration>";
    var c1 = (PluginConfiguration)ser.Deserialize(new System.IO.StringReader(pre));
    Check("PR24 absent library keys take the new defaults", c1.UseLibrarySelection && c1.EnabledLibraryIds == "" && c1.ExcludedLibraryIds == "");
    Check("PR24 watched-only + auto-archival unchanged", c1.RequireWatched && c1.AutoStubDaysOld == 0);
    var legacy = pre.Replace("</PluginConfiguration>", "  <UseLibrarySelection>false</UseLibrarySelection>\n  <StubEpisodes>false</StubEpisodes>\n</PluginConfiguration>");
    var c2 = (PluginConfiguration)ser.Deserialize(new System.IO.StringReader(legacy));
    Check("PR24 saved legacy mode kept", !c2.UseLibrarySelection && !c2.StubEpisodes);
    var picked = pre.Replace("</PluginConfiguration>", "  <UseLibrarySelection>true</UseLibrarySelection>\n  <EnabledLibraryIds>abc</EnabledLibraryIds>\n  <ExcludedLibraryIds>def</ExcludedLibraryIds>\n</PluginConfiguration>");
    var c3 = (PluginConfiguration)ser.Deserialize(new System.IO.StringReader(picked));
    Check("PR24 saved allow/deny lists kept", c3.UseLibrarySelection && c3.EnabledLibraryIds == "abc" && c3.ExcludedLibraryIds == "def");
});

Test("PR25 config page: all-library default + exclusion picker + honest delete/backup wording + conditional restore promise", () =>
{
    string html = FindConfigPage();
    html ??= "";
    Check("PR25 exclusion field present", html.Contains("name=\"ExcludedLibraryIds\""));
    Check("PR25 auto-include stated", html.Contains("New libraries are included automatically"));
    Check("PR25 excluded-library delete explained", html.Contains("normal Jellyfin delete") && html.Contains("excluded"));
    Check("PR25 not-a-backup stated", html.Contains("not a backup"));
    Check("PR25 restore promise conditional on provider", html.Contains("restorePromise") && html.Contains("Play cannot re-request"));
    Check("PR25 checkbox phrase kept", html.Contains("Request restoration when playing archived videos"));
});

Test("PR26 config page: every checkbox label carries the inline height fix (jellyfin-web strips <style> tags)", () =>
{
    // Native .emby-checkbox-label pins rows to 2.35em (one line); the plugin's long labels
    // wrap at narrow widths and the overflow collides with the next row (user report
    // ibb.co/sJ6G712z, fixed in b38bcb7). jellyfin-web strips <style> blocks on page
    // injection, so the fix must live in inline style attributes - this test pins both
    // halves: every checkbox label has the fix, and the page adds no <style> dependency.
    string html = FindConfigPage();
    Check("PR26 configPage located", html != null);
    html ??= "";
    var labels = System.Text.RegularExpressions.Regex.Matches(html, "<label[^>]*>\\s*<input is=\"emby-checkbox\"");
    Check("PR26 checkbox labels found (static + generated)", labels.Count >= 10, labels.Count.ToString());
    int missing = 0;
    foreach (System.Text.RegularExpressions.Match m in labels)
        if (!(m.Value.Contains("height:auto") && m.Value.Contains("min-height:2.35em"))) missing++;
    Check("PR26 all checkbox labels carry inline height:auto + min-height:2.35em", missing == 0, missing + " label(s) missing the fix");
    Check("PR26 no style-tag dependency (stripped by jellyfin-web on injection)", !html.Contains("<style>") && !html.Contains("</style>"));
});

// ================= container batches (season/series), exclusion precedence, picker guards =================

Test("S1 season delete batches eligible episodes; ambiguous/no-file children skipped with reasons; container untouched", () =>
{
    var data = Path.Combine(tmpRoot, "s1-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 120); // stub-sized, no marker -> ambiguous
    var e3 = new FakeEpisode(); e3.Id = Guid.NewGuid(); e3.Name = "E3"; e3.ParentId = season.Id;
    e3.Path = Path.Combine(showDir, "S01E03.mkv"); // no file at all
    var children = new List<BaseItem> { e1, e2, e3 };
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (a, al, pu, sk, fl, pp) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()));
    Check("S1 nothing pending", pp.Count == 0, string.Join(" | ", pp));
    Check("S1 one archived", a == 1, "a=" + a);
    Check("S1 none already", al == 0, "al=" + al);
    Check("S1 two skipped", sk.Count == 2, string.Join(" | ", sk));
    Check("S1 ambiguous reason", sk.Any(s => s.Contains("E2") && s.Contains("identified")), string.Join(" | ", sk));
    Check("S1 no-file reason", sk.Any(s => s.Contains("E3") && s.Contains("no file")), string.Join(" | ", sk));
    Check("S1 no failures", fl.Count == 0, string.Join(" | ", fl));
    Check("S1 E1 stubbed on disk", StubFormat.Inspect(e1.Path).IsConfirmedStub);
    Check("S1 E1 registry stubbed", EntryState(env.Reg, e1.Path) == "stubbed");
    Check("S1 E2 file untouched", new FileInfo(e2.Path).Length == 120);
    Check("S1 season dir preserved", Directory.Exists(showDir));
});


Test("S10 fully archived season second delete purges stubs + removes entries entry-only (no 3rd delete, no native fall-through)", () =>
{
    var data = Path.Combine(tmpRoot, "s10-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2 };
    var deletes = new List<BaseItem>(); var delOpts = new List<DeleteOptions>();
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); delOpts.Add((DeleteOptions)a[1]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var http1 = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, http1, "DELETE");
    Check("S10 first delete archived (204, no entry delete)", r1.Status == 204 && !r1.NextCalled && deletes.Count == 0, "st=" + r1.Status + " next=" + r1.NextCalled);
    Check("S10 both stubbed after first delete", StubFormat.Inspect(e1.Path).IsConfirmedStub && StubFormat.Inspect(e2.Path).IsConfirmedStub);
    var http2 = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r2 = RunFilterDelete(env.Svc, http2, "DELETE");
    Check("S10 second delete 204, no native fall-through", r2.Status == 204 && !r2.NextCalled, "st=" + r2.Status + " next=" + r2.NextCalled);
    Check("S10 season entry removed entry-only (Jellyfin cascades descendants; DeleteFileLocation=false)",
        deletes.Count == 1 && deletes[0].Id == season.Id && !delOpts[0].DeleteFileLocation,
        "deletes=" + deletes.Count);
    Check("S10 stubs purged on disk", !File.Exists(e1.Path) && !File.Exists(e2.Path));
    Check("S10 registry entries tombstoned", EntryState(env.Reg, e1.Path) == "deleted" && EntryState(env.Reg, e2.Path) == "deleted");
    Check("S10 empty show dir kept (no filesystem cleanup at all)", Directory.Exists(showDir));
});

Test("S11 already-empty container entry-only delete, not 409", () =>
{
    var data = Path.Combine(tmpRoot, "s11-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var deletes = new List<BaseItem>(); var delOpts = new List<DeleteOptions>();
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return new List<BaseItem>();
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && g == season.Id ? (object)season : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); delOpts.Add((DeleteOptions)a[1]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var http = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r = RunFilterDelete(env.Svc, http, "DELETE");
    Check("S11 empty container: 204 + entry-only delete, no native fall-through", r.Status == 204 && !r.NextCalled && deletes.Count == 1 && deletes[0].Id == season.Id && !delOpts[0].DeleteFileLocation, "st=" + r.Status + " next=" + r.NextCalled + " del=" + deletes.Count);
    Check("S11 empty show dir kept (no filesystem cleanup at all)", Directory.Exists(showDir));
});

Test("S12 mixed container (archived + real episode skipped by safety rule) keeps container - no fall-through", () =>
{
    var data = Path.Combine(tmpRoot, "s12-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var excl = Path.Combine(showDir, "keep"); Directory.CreateDirectory(excl);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2-excluded"; e2.ParentId = season.Id;
    e2.Path = BigFile(Path.Combine(excl, "S01E02.mkv"), 400000); // excluded path -> skipped
    var children = new List<BaseItem> { e1, e2 };
    var deletes = new List<BaseItem>();
    var env = MakeEnv(item: season, data: data, cfg: c => { c.ExcludedPaths = excl; }, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (ok1, _) = env.Svc.StubItemCoreForUser(e1, Initiator.FromUser(env.User.Id.ToString()));
    Check("S12 E1 archived", ok1 && StubFormat.Inspect(e1.Path).IsConfirmedStub);
    var http = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r = RunFilterDelete(env.Svc, http, "DELETE");
    Check("S12 no entry delete + no native delete (blocked by skipped child)", !r.NextCalled && deletes.Count == 0, "st=" + r.Status + " next=" + r.NextCalled + " del=" + deletes.Count);
    Check("S12 partial 200 (not native delete)", r.Status == 200, "st=" + r.Status);
    Check("S12 stub still on disk (mixed/blocked case keeps it)", StubFormat.Inspect(e1.Path).IsConfirmedStub);
    Check("S12 excluded real file untouched", new FileInfo(e2.Path).Length == 400000);
});

Test("V110a Folder-container with movie child archives then purge+entry-only removal (non-episode video type)", () =>
{
    var data = Path.Combine(tmpRoot, "v110a-" + Guid.NewGuid().ToString("N"));
    var folder = new FakeSeason(); folder.Id = Guid.NewGuid(); folder.Name = "Movie Folder"; folder.Path = Path.Combine(data, "Movie"); Directory.CreateDirectory(folder.Path);
    var mv = new Movie(); mv.Id = Guid.NewGuid(); mv.Name = "M"; mv.Path = BigFile(Path.Combine(folder.Path, "M.mkv"), 400000); mv.ParentId = folder.Id;
    var children = new List<BaseItem> { mv };
    var deletes = new List<BaseItem>();
    var env = MakeEnv(item: folder, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == folder.Id ? (object)folder : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var http1 = MakeHttpContext(env.Svc, "/Items/" + folder.Id, "DELETE", apiKey: true);
    var r1 = RunFilterDelete(env.Svc, http1, "DELETE");
    Check("V110a first delete archived movie (204)", r1.Status == 204 && !r1.NextCalled && deletes.Count == 0, "st=" + r1.Status);
    Check("V110a movie stubbed", StubFormat.Inspect(mv.Path).IsConfirmedStub);
    var http2 = MakeHttpContext(env.Svc, "/Items/" + folder.Id, "DELETE", apiKey: true);
    var r2 = RunFilterDelete(env.Svc, http2, "DELETE");
    Check("V110a second delete purged + folder entry removed entry-only (cascade covers the movie)", r2.Status == 204 && !r2.NextCalled && deletes.Count == 1 && deletes[0].Id == folder.Id, "st=" + r2.Status + " del=" + deletes.Count);
    Check("V110a stub file removed, folder dir kept (no filesystem cleanup)", !File.Exists(mv.Path) && Directory.Exists(folder.Path));
});

Test("S14 multi-season series - archive all then purge + entry-only removal", () =>
{
    var data = Path.Combine(tmpRoot, "s14-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show"; series.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "S1E1"; e1.ParentId = Guid.NewGuid(); e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "S2E1"; e2.ParentId = Guid.NewGuid(); e2.SeriesId = series.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S02E01.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2 };
    var deletes = new List<BaseItem>();
    var env = MakeEnv(item: series, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == series.Id ? (object)series : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var h1 = MakeHttpContext(env.Svc, "/Items/" + series.Id, "DELETE", userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, h1, "DELETE");
    Check("S14 first delete archived (204)", r1.Status == 204 && !r1.NextCalled, "st=" + r1.Status);
    var h2 = MakeHttpContext(env.Svc, "/Items/" + series.Id, "DELETE", userId: env.User.Id);
    var r2 = RunFilterDelete(env.Svc, h2, "DELETE");
    Check("S14 second delete purged + series entry removed entry-only (cascade covers episodes)", r2.Status == 204 && !r2.NextCalled && deletes.Count == 1 && deletes[0].Id == series.Id, "st=" + r2.Status + " del=" + deletes.Count);
    Check("S14 both stubs removed, show dir kept (no filesystem cleanup)", !File.Exists(e1.Path) && !File.Exists(e2.Path) && Directory.Exists(showDir));
    Check("S14 registry tombstoned", EntryState(env.Reg, e1.Path) == "deleted" && EntryState(env.Reg, e2.Path) == "deleted");
});

Test("S15 direct movie delete - archive then purge + entry-only removal (single-item path, no 3rd delete)", () =>
{
    var data = Path.Combine(tmpRoot, "s15-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "Movie.mkv"), 400000);
    var mv = MovieFile(pth, "Movie");
    var deletes = new List<BaseItem>(); var delOpts = new List<DeleteOptions>();
    var env = MakeEnv(item: mv, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return new List<BaseItem> { mv };
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && g == mv.Id ? (object)mv : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); delOpts.Add((DeleteOptions)a[1]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var h1 = MakeHttpContext(env.Svc, "/Items/" + mv.Id, "DELETE", userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, h1, "DELETE");
    Check("S15 movie archived", r1.Status == 204 && StubFormat.Inspect(pth).IsConfirmedStub);
    var h2 = MakeHttpContext(env.Svc, "/Items/" + mv.Id, "DELETE", userId: env.User.Id);
    var r2 = RunFilterDelete(env.Svc, h2, "DELETE");
    Check("S15 movie purged + entry removed entry-only (no native fall-through)", r2.Status == 204 && !r2.NextCalled && deletes.Count == 1 && deletes[0].Id == mv.Id && !delOpts[0].DeleteFileLocation, "st=" + r2.Status + " next=" + r2.NextCalled + " del=" + deletes.Count);
    Check("S15 file gone", !File.Exists(pth));
    Check("S15 tombstoned", EntryState(env.Reg, pth) == "deleted");
});

Test("V110b orphan stub file (library lost the item) - container entry removed, stub file + registry untouched", () =>
{
    var data = Path.Combine(tmpRoot, "v110b-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var children = new List<BaseItem> { e1 };
    var deletes = new List<BaseItem>();
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var h1 = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, h1, "DELETE");
    Check("V110b first delete archived", r1.Status == 204 && StubFormat.Inspect(e1.Path).IsConfirmedStub);
    children.Clear(); // library lost track of the episode; registry still holds a stubbed entry
    var h2 = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r2 = RunFilterDelete(env.Svc, h2, "DELETE");
    Check("V110b container entry removed entry-only", r2.Status == 204 && !r2.NextCalled && deletes.Count == 1 && deletes[0].Id == season.Id, "st=" + r2.Status + " del=" + deletes.Count);
    Check("V110b stub file preserved (never FS-deleted)", StubFormat.Inspect(e1.Path).IsConfirmedStub);
    Check("V110b registry state untouched (still stubbed)", EntryState(env.Reg, e1.Path) == "stubbed");
});

Test("V110c unrelated unknown-extension file inside the deletion target survives entry-only removal", () =>
{
    var data = Path.Combine(tmpRoot, "v110c-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var children = new List<BaseItem> { e1 };
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var h1 = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, h1, "DELETE");
    Check("V110c first delete archived", r1.Status == 204);
    File.WriteAllText(Path.Combine(showDir, "notes.dat"), "keep me");
    var h2 = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r2 = RunFilterDelete(env.Svc, h2, "DELETE");
    Check("V110c entry removed (204)", r2.Status == 204 && !r2.NextCalled, "st=" + r2.Status);
    Check("V110c stray file preserved + dir kept alive", File.Exists(Path.Combine(showDir, "notes.dat")) && Directory.Exists(showDir));
});

Test("V110d sidecars survive entry-only removal (no allowlist-driven deletion)", () =>
{
    var data = Path.Combine(tmpRoot, "v110d-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    File.WriteAllText(Path.Combine(showDir, "poster.jpg"), "jpg");
    File.WriteAllText(Path.Combine(showDir, "S01E01.en.srt"), "sub");
    var children = new List<BaseItem> { e1 };
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var h1 = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, h1, "DELETE");
    Check("V110d first delete archived", r1.Status == 204);
    var h2 = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r2 = RunFilterDelete(env.Svc, h2, "DELETE");
    Check("V110d entry removed (204)", r2.Status == 204 && !r2.NextCalled, "st=" + r2.Status);
    Check("V110d sidecars preserved + dir kept alive", File.Exists(Path.Combine(showDir, "poster.jpg")) && File.Exists(Path.Combine(showDir, "S01E01.en.srt")) && Directory.Exists(showDir));
});

Test("S16 media reappearing BETWEEN purge and entry removal survives (entry-only, no FS operation)", () =>
{
    var data = Path.Combine(tmpRoot, "s16-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "Movie.mkv"), 400000);
    var mv = MovieFile(pth, "Movie");
    var deletes = new List<BaseItem>();
    var env = MakeEnv(item: mv, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return new List<BaseItem> { mv };
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && g == mv.Id ? (object)mv : null;
        // RACE: a restore lands exactly between purge and entry removal - the file reappears
        // while the entry-only delete is being executed. Entry-only delete never touches files.
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); BigFile(pth, 400000); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var h1 = MakeHttpContext(env.Svc, "/Items/" + mv.Id, "DELETE", userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, h1, "DELETE");
    Check("S16 archived", r1.Status == 204 && StubFormat.Inspect(pth).IsConfirmedStub);
    var h2 = MakeHttpContext(env.Svc, "/Items/" + mv.Id, "DELETE", userId: env.User.Id);
    var r2 = RunFilterDelete(env.Svc, h2, "DELETE");
    Check("S16 purged + entry removal attempted entry-only, no native fall-through", r2.Status == 204 && !r2.NextCalled && deletes.Count == 1, "st=" + r2.Status + " next=" + r2.NextCalled + " del=" + deletes.Count);
    Check("S16 reappeared media survives untouched (race landed mid-request)", File.Exists(pth) && new FileInfo(pth).Length == 400000);
    Check("S16 tombstone intact (re-requestable)", EntryState(env.Reg, pth) == "deleted");
});

Test("S16b entry removal refuses when the item's file is present again (restored entry never discarded)", () =>
{
    var data = Path.Combine(tmpRoot, "s16b-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "Movie.mkv"), 400000);
    var mv = MovieFile(pth, "Movie");
    var deletes = new List<BaseItem>();
    var env = MakeEnv(item: mv, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); return null; }
        return null;
    });
    BigFile(pth, 400000); // real file present
    var ok = env.Svc.RemoveEntryOnly(mv);
    Check("S16b refused, entry kept, no DeleteItem call", !ok && deletes.Count == 0 && File.Exists(pth));
});

Test("S19 tombstoned/missing-file retry removes the leftover entry entry-only - NEVER native fall-through", () =>
{
    var data = Path.Combine(tmpRoot, "s19-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "Movie.mkv"), 400000);
    var mv = MovieFile(pth, "Movie");
    var deletes = new List<BaseItem>(); var delOpts = new List<DeleteOptions>();
    var env = MakeEnv(item: mv, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return new List<BaseItem> { mv };
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && g == mv.Id ? (object)mv : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); delOpts.Add((DeleteOptions)a[1]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var h1 = MakeHttpContext(env.Svc, "/Items/" + mv.Id, "DELETE", userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, h1, "DELETE");
    Check("S19 archived", r1.Status == 204 && StubFormat.Inspect(pth).IsConfirmedStub);
    // Simulate: purged (file gone + tombstoned) but the entry removal did NOT complete (entry still in library)
    var (pok, pmsg) = env.Svc.PurgeItemForUser(mv.Id.ToString(), Initiator.FromUser(env.User.Id.ToString()));
    if (!pok) throw new Exception("S19 precondition purge failed: " + pmsg);
    Check("S19 precondition: tombstoned, file gone, entry still present", EntryState(env.Reg, pth) == "deleted" && !File.Exists(pth));
    var h2 = MakeHttpContext(env.Svc, "/Items/" + mv.Id, "DELETE", userId: env.User.Id);
    var r2 = RunFilterDelete(env.Svc, h2, "DELETE");
    Check("S19 retry: entry removed entry-only (204), no native fall-through", r2.Status == 204 && !r2.NextCalled && deletes.Count == 1 && deletes[0].Id == mv.Id && !delOpts[0].DeleteFileLocation, "st=" + r2.Status + " next=" + r2.NextCalled + " del=" + deletes.Count);
});

Test("S20 entry removal failure is reported honestly (500, never a false 204, never native)", () =>
{
    var data = Path.Combine(tmpRoot, "s20-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "Movie.mkv"), 400000);
    var mv = MovieFile(pth, "Movie");
    var env = MakeEnv(item: mv, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return new List<BaseItem> { mv };
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && g == mv.Id ? (object)mv : null;
        if (m.Name == "DeleteItem") throw new InvalidOperationException("db unavailable");
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var h1 = MakeHttpContext(env.Svc, "/Items/" + mv.Id, "DELETE", userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, h1, "DELETE");
    Check("S20 archived", r1.Status == 204);
    var h2 = MakeHttpContext(env.Svc, "/Items/" + mv.Id, "DELETE", userId: env.User.Id);
    var r2 = RunFilterDelete(env.Svc, h2, "DELETE");
    Check("S20 honest 500 (purged but entry kept), no native fall-through", r2.Status == 500 && !r2.NextCalled, "st=" + r2.Status + " next=" + r2.NextCalled);
    Check("S20 tombstone intact for retry", EntryState(env.Reg, pth) == "deleted");
});

Test("S17 alternate versions / extras siblings survive single-item purge (native delete-path trap avoided)", () =>
{
    var data = Path.Combine(tmpRoot, "s17-" + Guid.NewGuid().ToString("N"));
    var movDir = Path.Combine(data, "Film (2021)"); Directory.CreateDirectory(movDir);
    var pth = BigFile(Path.Combine(movDir, "Film.2021.mkv"), 400000);
    var alt = BigFile(Path.Combine(movDir, "Film.2021.DV.mkv"), 400000); // alternate version, same folder
    var extra = Path.Combine(movDir, "trailer.mkv"); File.WriteAllText(extra, "x");
    var mv = MovieFile(pth, "Film");
    var env = MakeEnv(item: mv, data: data);
    var h1 = MakeHttpContext(env.Svc, "/Items/" + mv.Id, "DELETE", userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, h1, "DELETE");
    Check("S17 archived", r1.Status == 204 && StubFormat.Inspect(pth).IsConfirmedStub);
    var h2 = MakeHttpContext(env.Svc, "/Items/" + mv.Id, "DELETE", userId: env.User.Id);
    var r2 = RunFilterDelete(env.Svc, h2, "DELETE");
    Check("S17 purged + entry removed", r2.Status == 204 && !r2.NextCalled && !File.Exists(pth));
    Check("S17 alternate version + extra preserved", File.Exists(alt) && File.Exists(extra));
});

Test("S18 nested container media enumerated recursively - real nested video archived, vouched nested stub preserved in mixed mode, no entry delete", () =>
{
    var data = Path.Combine(tmpRoot, "s18-" + Guid.NewGuid().ToString("N"));
    var folder = new FakeSeason(); folder.Id = Guid.NewGuid(); folder.Name = "Deep"; folder.Path = Path.Combine(data, "Deep"); Directory.CreateDirectory(folder.Path);
    var sub = Path.Combine(folder.Path, "sub"); Directory.CreateDirectory(sub);
    var nestedStub = new FakeEpisode(); nestedStub.Id = Guid.NewGuid(); nestedStub.Name = "NestedStub"; nestedStub.ParentId = folder.Id;
    nestedStub.Path = BigFile(Path.Combine(sub, "N1.mkv"), 400000);
    var nestedReal = new FakeEpisode(); nestedReal.Id = Guid.NewGuid(); nestedReal.Name = "NestedReal"; nestedReal.ParentId = folder.Id;
    nestedReal.Path = BigFile(Path.Combine(sub, "N2.mkv"), 400000);
    var children = new List<BaseItem> { nestedStub, nestedReal };
    var deletes = new List<BaseItem>(); var queries = new List<InternalItemsQuery>();
    var env = MakeEnv(item: folder, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") { if (a.Length > 0 && a[0] is InternalItemsQuery q) queries.Add(q); return children; }
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == folder.Id ? (object)folder : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (ok1, _) = env.Svc.StubItemCoreForUser(nestedStub, Initiator.FromUser(env.User.Id.ToString()));
    Check("S18 nested stub archived", ok1);
    var h1 = MakeHttpContext(env.Svc, "/Items/" + folder.Id, "DELETE", userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, h1, "DELETE");
    Check("S18 container enumeration query is recursive (nested media not missed)", queries.Any(q => q.Recursive), "queries=" + queries.Count + " recursive=" + string.Join(",", queries.Select(q => q.Recursive)));
    var txt1 = r1.Result is Microsoft.AspNetCore.Mvc.ObjectResult o1 ? (string)o1.Value : "";
    Check("S18 nested real video seen + archived, vouched nested stub preserved in mixed mode (honest 200 kept-line, no entry delete, no native fall-through)",
        r1.Status == 200 && txt1.Contains("kept") && !r1.NextCalled && deletes.Count == 0, "st=" + r1.Status + " next=" + r1.NextCalled + " del=" + deletes.Count);
    Check("S18 nested real file archived (replaced by stub), nested stub file preserved",
        StubFormat.Inspect(nestedReal.Path).IsConfirmedStub && StubFormat.Inspect(nestedStub.Path).IsConfirmedStub);
});

Test("S21 restored-descendant guard - unit level (probe-based) and through the real container-delete filter", () =>
{
    var data = Path.Combine(tmpRoot, "s21-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2 };
    bool guardPhase = false; // only the filter's second delete may inject the race
    var deletes = new List<BaseItem>();
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList")
        {
            // RACE injection: during the second delete's GUARD enumeration both stubs are
            // already purged (files absent) - E1's media reappears at that exact moment.
            if (guardPhase && !File.Exists(e1.Path) && !File.Exists(e2.Path)) BigFile(e1.Path, 400000);
            return children;
        }
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    // unit level: probe-based (only CONFIRMED absence counts; uncertain fails closed via the seam)
    File.Delete(e1.Path); File.Delete(e2.Path);
    Check("S21 unit: all confirmed-absent -> false", !env.Svc.HasRestoredDescendant(season));
    BigFile(e2.Path, 400000);
    Check("S21 unit: one present -> true", env.Svc.HasRestoredDescendant(season));
    var prevSeam = ArchiveFileProbe.TestSeam;
    ArchiveFileProbe.TestSeam = p => p == e1.Path ? ArchiveFileState.Uncertain : ArchiveFileState.VerifiedMissing;
    Check("S21 unit: uncertain storage fails closed -> true", env.Svc.HasRestoredDescendant(season));
    ArchiveFileProbe.TestSeam = prevSeam;
    File.Delete(e1.Path); File.Delete(e2.Path);
    Check("S21 unit: absent again -> false", !env.Svc.HasRestoredDescendant(season));
    // filter level: restore the media, first delete archives both, second delete must KEEP the container entry
    BigFile(e1.Path, 400000); BigFile(e2.Path, 400000);
    var h1 = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, h1, "DELETE");
    Check("S21 filter: first delete archived both episodes", r1.Status == 204 && StubFormat.Inspect(e1.Path).IsConfirmedStub && StubFormat.Inspect(e2.Path).IsConfirmedStub && deletes.Count == 0, "st=" + r1.Status);
    guardPhase = true;
    var h2 = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r2 = RunFilterDelete(env.Svc, h2, "DELETE");
    Check("S21 filter: reappeared descendant -> 409, entries kept, no DeleteItem", r2.Status == 409 && !r2.NextCalled && deletes.Count == 0, "st=" + r2.Status + " next=" + r2.NextCalled + " del=" + deletes.Count);
    Check("S21 filter: reappeared media untouched, tombstones kept", File.Exists(e1.Path) && new FileInfo(e1.Path).Length == 400000 && EntryState(env.Reg, e1.Path) == "deleted" && EntryState(env.Reg, e2.Path) == "deleted");
});

Test("S25 bulk fully-purged container - container entry removed entry-only (reuses the single-item clean-branch logic)", () =>
{
    var data = Path.Combine(tmpRoot, "s25-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2 };
    var deletes = new List<BaseItem>(); var delOpts = new List<DeleteOptions>();
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); delOpts.Add((DeleteOptions)a[1]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var h1 = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, h1, "DELETE");
    Check("S25 first delete archived both (container kept)", r1.Status == 204 && StubFormat.Inspect(e1.Path).IsConfirmedStub && StubFormat.Inspect(e2.Path).IsConfirmedStub && deletes.Count == 0, "st=" + r1.Status);
    var h2 = MakeHttpContext(env.Svc, "/Items/", "DELETE", season.Id.ToString(), userId: env.User.Id);
    var r2 = RunFilterDelete(env.Svc, h2, "DELETE");
    Check("S25 bulk: purged + container entry removed entry-only, no native", r2.Status == 204 && !r2.NextCalled && deletes.Count == 1 && deletes[0].Id == season.Id && !delOpts[0].DeleteFileLocation, "st=" + r2.Status + " next=" + r2.NextCalled + " del=" + deletes.Count);
    Check("S25 stubs purged + tombstoned", !File.Exists(e1.Path) && !File.Exists(e2.Path) && EntryState(env.Reg, e1.Path) == "deleted" && EntryState(env.Reg, e2.Path) == "deleted");
});

Test("S26 bulk all-archived selection - every purged item's entry removed entry-only", () =>
{
    var data = Path.Combine(tmpRoot, "s26-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var p1 = BigFile(Path.Combine(data, "M1.mkv"), 400000);
    var p2 = BigFile(Path.Combine(data, "M2.mkv"), 400000);
    var m1 = MovieFile(p1, "M1"); var m2 = MovieFile(p2, "M2");
    var deletes = new List<BaseItem>(); var delOpts = new List<DeleteOptions>();
    var lib = new Dictionary<Guid, BaseItem> { [m1.Id] = m1, [m2.Id] = m2 };
    var env = MakeEnv(item: m1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return new List<BaseItem> { m1, m2 };
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && lib.TryGetValue(g, out var it) ? it : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); delOpts.Add((DeleteOptions)a[1]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var h1 = MakeHttpContext(env.Svc, "/Items/", "DELETE", m1.Id + "," + m2.Id, userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, h1, "DELETE");
    Check("S26 first bulk archived both", r1.Status == 204 && StubFormat.Inspect(p1).IsConfirmedStub && StubFormat.Inspect(p2).IsConfirmedStub && deletes.Count == 0, "st=" + r1.Status);
    var h2 = MakeHttpContext(env.Svc, "/Items/", "DELETE", m1.Id + "," + m2.Id, userId: env.User.Id);
    var r2 = RunFilterDelete(env.Svc, h2, "DELETE");
    Check("S26 second bulk: purged + BOTH entries removed entry-only, no native",
        r2.Status == 204 && !r2.NextCalled && deletes.Count == 2
        && deletes.Select(x => x.Id).ToHashSet().SetEquals(new[] { m1.Id, m2.Id })
        && delOpts.All(o => !o.DeleteFileLocation),
        "st=" + r2.Status + " next=" + r2.NextCalled + " del=" + deletes.Count);
    Check("S26 files gone + tombstoned", !File.Exists(p1) && !File.Exists(p2) && EntryState(env.Reg, p1) == "deleted" && EntryState(env.Reg, p2) == "deleted");
});

Test("S22 bulk tombstoned retry - leftover entry removed entry-only, never native, honest 204", () =>
{
    var data = Path.Combine(tmpRoot, "s22-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "Movie.mkv"), 400000);
    var mv = MovieFile(pth, "Movie");
    var deletes = new List<BaseItem>(); var delOpts = new List<DeleteOptions>();
    var env = MakeEnv(item: mv, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return new List<BaseItem> { mv };
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && g == mv.Id ? (object)mv : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); delOpts.Add((DeleteOptions)a[1]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (ok1, m1) = env.Svc.StubItemCoreForUser(mv, Initiator.FromUser(env.User.Id.ToString()));
    Check("S22 archived", ok1 && StubFormat.Inspect(pth).IsConfirmedStub, m1);
    var (ok2, m2) = env.Svc.PurgeItemForUser(mv.Id.ToString(), Initiator.FromUser(env.User.Id.ToString()));
    Check("S22 purged (tombstoned, file gone, entry still in library)", ok2 && !File.Exists(pth) && EntryState(env.Reg, pth) == "deleted", m2);
    var http = MakeHttpContext(env.Svc, "/Items/", "DELETE", mv.Id.ToString(), userId: env.User.Id);
    var r = RunFilterDelete(env.Svc, http, "DELETE");
    Check("S22 bulk intercepts tombstoned id (no native), entry-only removal, 204",
        r.Status == 204 && !r.NextCalled && deletes.Count == 1 && deletes[0].Id == mv.Id && !delOpts[0].DeleteFileLocation,
        "st=" + r.Status + " next=" + r.NextCalled + " del=" + deletes.Count);
    Check("S22 tombstone intact", EntryState(env.Reg, pth) == "deleted");
});

Test("S23 bulk mixed - regular archives while the tombstoned selection member gets entry-only removal", () =>
{
    var data = Path.Combine(tmpRoot, "s23-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var pth1 = BigFile(Path.Combine(data, "Movie1.mkv"), 400000);
    var mv1 = MovieFile(pth1, "Movie1");
    var pth2 = BigFile(Path.Combine(data, "Movie2.mkv"), 400000);
    var mv2 = MovieFile(pth2, "Movie2");
    var deletes = new List<BaseItem>();
    var lib = new Dictionary<Guid, BaseItem> { [mv1.Id] = mv1, [mv2.Id] = mv2 };
    var env = MakeEnv(item: mv1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return new List<BaseItem> { mv1, mv2 };
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && lib.TryGetValue(g, out var it) ? it : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (ok1, _) = env.Svc.StubItemCoreForUser(mv1, Initiator.FromUser(env.User.Id.ToString()));
    var (ok2, _) = env.Svc.PurgeItemForUser(mv1.Id.ToString(), Initiator.FromUser(env.User.Id.ToString()));
    Check("S23 setup: mv1 tombstoned, mv2 real", ok1 && ok2 && !File.Exists(pth1) && EntryState(env.Reg, pth1) == "deleted");
    var http = MakeHttpContext(env.Svc, "/Items/", "DELETE", mv1.Id + "," + mv2.Id, userId: env.User.Id);
    var r = RunFilterDelete(env.Svc, http, "DELETE");
    Check("S23 bulk: mv2 archived, mv1 entry removed entry-only, no native",
        r.Status == 204 && !r.NextCalled && deletes.Count == 1 && deletes[0].Id == mv1.Id
        && StubFormat.Inspect(pth2).IsConfirmedStub && !File.Exists(pth1),
        "st=" + r.Status + " next=" + r.NextCalled + " del=" + deletes.Count);
});

Test("S24 bulk entry-removal failure reported honestly (200 with details, tombstone intact, never native)", () =>
{
    var data = Path.Combine(tmpRoot, "s24-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "Movie.mkv"), 400000);
    var mv = MovieFile(pth, "Movie");
    var env = MakeEnv(item: mv, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return new List<BaseItem> { mv };
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && g == mv.Id ? (object)mv : null;
        if (m.Name == "DeleteItem") throw new InvalidOperationException("db unavailable");
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (ok1, _) = env.Svc.StubItemCoreForUser(mv, Initiator.FromUser(env.User.Id.ToString()));
    var (ok2, _) = env.Svc.PurgeItemForUser(mv.Id.ToString(), Initiator.FromUser(env.User.Id.ToString()));
    Check("S24 setup purged", ok1 && ok2);
    var http = MakeHttpContext(env.Svc, "/Items/", "DELETE", mv.Id.ToString(), userId: env.User.Id);
    var r = RunFilterDelete(env.Svc, http, "DELETE");
    Check("S24 honest 200 with failure detail (not a false 204), no native", r.Status == 200 && !r.NextCalled, "st=" + r.Status + " next=" + r.NextCalled);
    Check("S24 tombstone intact for retry", EntryState(env.Reg, pth) == "deleted");
});

Test("S27 ClsGone is neutral - a tombstoned/file-gone child does not veto purging the remaining verified stubs (single container delete)", () =>
{
    var data = Path.Combine(tmpRoot, "s27-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2 };
    var deletes = new List<BaseItem>(); var delOpts = new List<DeleteOptions>();
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); delOpts.Add((DeleteOptions)a[1]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (ok1, _) = env.Svc.StubItemCoreForUser(e1, Initiator.FromUser(env.User.Id.ToString()));
    var (ok2, _) = env.Svc.StubItemCoreForUser(e2, Initiator.FromUser(env.User.Id.ToString()));
    var (ok3, _) = env.Svc.PurgeItemForUser(e2.Id.ToString(), Initiator.FromUser(env.User.Id.ToString())); // e2 -> tombstoned, file gone
    Check("S27 setup: e1 vouched stub, e2 tombstoned/file-gone", ok1 && ok2 && ok3 && StubFormat.Inspect(e1.Path).IsConfirmedStub && !File.Exists(e2.Path) && EntryState(env.Reg, e2.Path) == "deleted");
    var http = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r = RunFilterDelete(env.Svc, http, "DELETE");
    Check("S27 remaining stub purged despite the gone child, container entry removed entry-only",
        r.Status == 204 && !r.NextCalled && deletes.Count == 1 && deletes[0].Id == season.Id && !delOpts[0].DeleteFileLocation
        && !File.Exists(e1.Path) && EntryState(env.Reg, e1.Path) == "deleted",
        "st=" + r.Status + " del=" + deletes.Count + " e1exists=" + File.Exists(e1.Path));
});

Test("S28 bulk already-empty container - entry removed entry-only, consistent with individual deletion", () =>
{
    var data = Path.Combine(tmpRoot, "s28-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var deletes = new List<BaseItem>(); var delOpts = new List<DeleteOptions>();
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return new List<BaseItem>();
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && g == season.Id ? (object)season : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); delOpts.Add((DeleteOptions)a[1]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var http = MakeHttpContext(env.Svc, "/Items/", "DELETE", season.Id.ToString(), userId: env.User.Id);
    var r = RunFilterDelete(env.Svc, http, "DELETE");
    Check("S28 bulk empty container: entry-only removal, no native", r.Status == 204 && !r.NextCalled && deletes.Count == 1 && deletes[0].Id == season.Id && !delOpts[0].DeleteFileLocation, "st=" + r.Status + " next=" + r.NextCalled + " del=" + deletes.Count);
    Check("S28 empty dir retained (no cleanup)", Directory.Exists(showDir));
});

Test("S29 bulk fully-tombstoned container - entry removed entry-only, consistent with individual deletion", () =>
{
    var data = Path.Combine(tmpRoot, "s29-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = Path.Combine(showDir, "S01E01.mkv");
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = Path.Combine(showDir, "S01E02.mkv");
    var children = new List<BaseItem> { e1, e2 };
    var deletes = new List<BaseItem>(); var delOpts = new List<DeleteOptions>();
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); delOpts.Add((DeleteOptions)a[1]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    // both children: stubbed then purged (files gone, registry tombstoned) - no real files ever written
    PutEntry(env.Reg, e1.Id.ToString(), e1.Path, "deleted", null);
    PutEntry(env.Reg, e2.Id.ToString(), e2.Path, "deleted", null);
    var http = MakeHttpContext(env.Svc, "/Items/", "DELETE", season.Id.ToString(), userId: env.User.Id);
    var r = RunFilterDelete(env.Svc, http, "DELETE");
    Check("S29 bulk fully-tombstoned container: entry-only removal, no native", r.Status == 204 && !r.NextCalled && deletes.Count == 1 && deletes[0].Id == season.Id && !delOpts[0].DeleteFileLocation, "st=" + r.Status + " next=" + r.NextCalled + " del=" + deletes.Count);
    Check("S29 tombstones intact", EntryState(env.Reg, e1.Path) == "deleted" && EntryState(env.Reg, e2.Path) == "deleted");
});

Test("S30 bulk equivalent of S27 - a gone child does not veto purging; stub+gone container removed entry-only via bulk", () =>
{
    var data = Path.Combine(tmpRoot, "s30-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2 };
    var deletes = new List<BaseItem>(); var delOpts = new List<DeleteOptions>();
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); delOpts.Add((DeleteOptions)a[1]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (ok1, _) = env.Svc.StubItemCoreForUser(e1, Initiator.FromUser(env.User.Id.ToString()));
    var (ok2, _) = env.Svc.StubItemCoreForUser(e2, Initiator.FromUser(env.User.Id.ToString()));
    var (ok3, _) = env.Svc.PurgeItemForUser(e2.Id.ToString(), Initiator.FromUser(env.User.Id.ToString())); // e2 -> tombstoned, file gone
    Check("S30 setup: e1 vouched stub, e2 tombstoned/file-gone", ok1 && ok2 && ok3 && StubFormat.Inspect(e1.Path).IsConfirmedStub && !File.Exists(e2.Path) && EntryState(env.Reg, e2.Path) == "deleted");
    var http = MakeHttpContext(env.Svc, "/Items/", "DELETE", season.Id.ToString(), userId: env.User.Id);
    var r = RunFilterDelete(env.Svc, http, "DELETE");
    Check("S30 bulk: remaining stub purged, container entry removed entry-only, no native",
        r.Status == 204 && !r.NextCalled && deletes.Count == 1 && deletes[0].Id == season.Id && !delOpts[0].DeleteFileLocation
        && !File.Exists(e1.Path) && EntryState(env.Reg, e1.Path) == "deleted",
        "st=" + r.Status + " next=" + r.NextCalled + " del=" + deletes.Count);
});

Test("S34 container inside an excluded path rides native delete - exclusions always win (same rule as files)", () =>
{
    var data = Path.Combine(tmpRoot, "s34-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var children = new List<BaseItem> { e1 };
    var deletes = new List<BaseItem>();
    var libOverride = (Func<MethodInfo, object[], object>)((m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : (g == e1.Id ? (object)e1 : null)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var env = MakeEnv(item: season, data: data, cfg: c => { c.ExcludedPaths = showDir; }, libOverride: libOverride);
    var http = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    Check("S34 excluded container -> NotApplicable (native; never a 409 batch refusal)", Evaluate(env.Svc, http, season.Id.ToString()).Kind == "NotApplicable", Evaluate(env.Svc, http, season.Id.ToString()).Kind);
    var r = RunFilterDelete(env.Svc, http, "DELETE");
    Check("S34 native delete rides through, nothing archived", r.NextCalled && deletes.Count == 0 && !StubFormat.Inspect(e1.Path).IsConfirmedStub, "next=" + r.NextCalled + " del=" + deletes.Count);
    Check("S34 bulk gate: excluded container not blocked", BulkBlocked(env.Svc, MakeHttpContext(env.Svc, "/Items", "DELETE", queryIds: season.Id.ToString(), userId: env.User.Id)).Count == 0);
    // Control: without the exclusion the SAME container is batched - the exclusion is what flips the verdict
    var env2 = MakeEnv(item: season, data: data, libOverride: libOverride);
    var http2 = MakeHttpContext(env2.Svc, "/Items/" + season.Id, "DELETE", userId: env2.User.Id);
    Check("S34 control: same container without exclusion -> ArchiveContainer", Evaluate(env2.Svc, http2, season.Id.ToString()).Kind == "ArchiveContainer");
});

Test("S35 badge stash is never orphaned - cleanup runs even when a refresh replaced the picture (zero badge references)", () =>
{
    var data = Path.Combine(tmpRoot, "s35-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var art = Path.Combine(data, "art.png");
    using (var b = new SkiaSharp.SKBitmap(200, 120))
    {
        b.Erase(SkiaSharp.SKColors.Blue);
        using var img = SkiaSharp.SKImage.FromBitmap(b);
        using var d = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(art, d.ToArray());
    }
    var movie = MovieFile(BigFile(Path.Combine(data, "f.mkv"), 400000), "Orphan");
    movie.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = art, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    var env = MakeEnv(item: movie, data: data, persistResult: true);
    Check("S35 archive ok + badged", env.Svc.StubItemCore(movie).ok && StubBadge.IsBadgePath(data, movie.ImageInfos[0].Path), movie.ImageInfos[0].Path);
    var folder = StubBadge.ImagesFolder(data, movie.Id.ToString());
    Check("S35 stash exists", Directory.Exists(folder));
    // A metadata refresh replaced the badged picture with the provider image:
    // no ImageInfo points at badge artwork anymore (re-badge skipped, badge off).
    movie.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = art, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    var (ok1, m1) = env.Svc.UnstubItem(movie.Id.ToString()); // placeholder removed -> awaiting-restoration
    Check("S35 placeholder removed", ok1 && EntryState(env.Reg, movie.Path) == "awaiting-restoration", m1);
    BigFile(movie.Path); // the real file lands
    var (ok, msg) = env.Svc.UnstubItem(movie.Id.ToString());
    Check("S35 restored", ok && (msg ?? "").Contains("restored"), msg);
    Check("S35 stash folder deleted despite zero badge references (never orphaned)", !Directory.Exists(folder));
});

Test("S31 mixed container delete reports honestly - kept already-archived children are never a silent 204 (single-container path)", () =>
{
    var data = Path.Combine(tmpRoot, "s31-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = Path.Combine(showDir, "S01E02.mkv"); WriteStub(e2.Path, "opS31");
    var children = new List<BaseItem> { e1, e2 };
    var deletes = new List<BaseItem>();
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    PutEntry(env.Reg, e2.Id.ToString(), e2.Path, "stubbed", "opS31");
    var http = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r = RunFilterDelete(env.Svc, http, "DELETE");
    var txt = r.Result is Microsoft.AspNetCore.Mvc.ObjectResult o ? (string)o.Value : "";
    Check("S31 mixed container honest 200 (not a silent 204)", r.Status == 200 && txt.Contains("kept"), "st=" + r.Status + " txt=" + txt);
    Check("S31 regular archived, stub kept, no entry/native delete",
        StubFormat.Inspect(e1.Path).IsConfirmedStub && StubFormat.Inspect(e2.Path).IsConfirmedStub
        && deletes.Count == 0 && !r.NextCalled, "del=" + deletes.Count + " next=" + r.NextCalled);
    // Zero-action variant: ONLY unvouched placeholders -> nothing was done, never a silent success
    var data2 = Path.Combine(tmpRoot, "s31b-" + Guid.NewGuid().ToString("N"));
    var showDir2 = Path.Combine(data2, "Show"); Directory.CreateDirectory(showDir2);
    var season2 = new FakeSeason(); season2.Id = Guid.NewGuid(); season2.Name = "Season 2"; season2.Path = showDir2;
    var e3 = new FakeEpisode(); e3.Id = Guid.NewGuid(); e3.Name = "E3"; e3.ParentId = season2.Id;
    e3.Path = Path.Combine(showDir2, "S02E01.mkv"); WriteStub(e3.Path, "opS31b"); // no registry record -> unvouched
    var children2 = new List<BaseItem> { e3 };
    var env2 = MakeEnv(item: season2, data: data2, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children2;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season2.Id ? (object)season2 : children2.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var http2 = MakeHttpContext(env2.Svc, "/Items/" + season2.Id, "DELETE", userId: env2.User.Id);
    var r2 = RunFilterDelete(env2.Svc, http2, "DELETE");
    var txt2 = r2.Result is Microsoft.AspNetCore.Mvc.ObjectResult o2 ? (string)o2.Value : "";
    Check("S31 zero-action container honest 200 (never a silent 204)", r2.Status == 200 && txt2.Contains("kept"), "st=" + r2.Status + " txt=" + txt2);
    Check("S31 zero-action nothing deleted", deletes.Count == 0 && StubFormat.Inspect(e3.Path).IsConfirmedStub);
});

Test("S32 bulk container selection with kept already-archived children reports honestly (200), never a silent clean 204", () =>
{
    var data = Path.Combine(tmpRoot, "s32-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = Path.Combine(showDir, "S01E02.mkv"); WriteStub(e2.Path, "opS32");
    var children = new List<BaseItem> { e1, e2 };
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    PutEntry(env.Reg, e2.Id.ToString(), e2.Path, "stubbed", "opS32");
    var h = MakeHttpContext(env.Svc, "/Items", "DELETE", queryIds: season.Id.ToString(), userId: env.User.Id);
    var res = RunBulk(env.Svc, h, new[] { season.Id.ToString() });
    Check("S32 bulk mixed container honest 200 + kept line", BulkStatus(res) == 200 && BulkText(res).Contains("kept"), BulkStatus(res) + " " + BulkText(res));
    Check("S32 regular archived, stub kept", StubFormat.Inspect(e1.Path).IsConfirmedStub && StubFormat.Inspect(e2.Path).IsConfirmedStub);
});

Test("S33 reconciliation never writes over a corruption-quarantined registry (history + journal evidence preserved)", () =>
{
    var data = Path.Combine(tmpRoot, "s33-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var mediaPath = Path.Combine(data, "gone.mkv"); // absent: recovery must not invent anything
    StubJournal.Upsert(data, new JournalEntry { OpId = "opS33", Phase = JournalPhase.Preparing, Action = "stub",
        ItemId = Guid.NewGuid().ToString(), Path = mediaPath, TempPath = mediaPath + ".aod-opS33.tmp", CreatedAt = DateTime.UtcNow.ToString("o") });
    File.WriteAllText(Path.Combine(data, "registry.json"), "{ this is not json");
    var env = MakeEnv(data: data); // registry ctor quarantines; service ctor runs Reconcile
    Check("S33 registry flagged corrupted", env.Reg.CorruptionDetected);
    Check("S33 no auto-created empty registry.json (history never silently lost)", !File.Exists(Path.Combine(data, "registry.json")));
    Check("S33 quarantine copy kept", Directory.GetFiles(data, "registry.json.corrupt-*").Length == 1);
    Check("S33 journal evidence preserved (record not consumed)", StubJournal.Load(data).Any(x => x.OpId == "opS33"));
    Check("S33 ResolveCorruption refuses without a restored file", !env.Reg.ResolveCorruption());
});

Test("S2 exclusions always win: same id in allow+exclude lists, and excluded library nested inside a covered root", () =>
{
    var dataA = Path.Combine(tmpRoot, "s2a-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dataA);
    var idA = Guid.NewGuid().ToString();
    var mvA = MovieFile(BigFile(Path.Combine(dataA, "m.mkv"), 400000));
    var envA = MakeEnv(item: mvA, data: dataA,
        cfg: c => { c.UseLibrarySelection = true; c.EnabledLibraryIds = idA; c.ExcludedLibraryIds = idA; },
        libOverride: (m, a) => m.Name == "GetVirtualFolders"
            ? (object)new List<MediaBrowser.Model.Entities.VirtualFolderInfo> { new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = idA, Name = "A", Locations = new[] { dataA } } }
            : m.Name == "GetItemById" ? (a.Length > 0 && a[0] is Guid g && g == mvA.Id ? mvA : null) : null);
    var httpA = MakeHttpContext(envA.Svc, "/Items/" + mvA.Id, "DELETE", userId: envA.User.Id);
    Check("S2a allow+exclude conflict -> excluded wins (native delete)", Evaluate(envA.Svc, httpA, mvA.Id.ToString()).Kind == "NotApplicable");

    var dataB = Path.Combine(tmpRoot, "s2b-" + Guid.NewGuid().ToString("N"));
    var kids = Path.Combine(dataB, "Kids"); Directory.CreateDirectory(kids);
    var idK = Guid.NewGuid().ToString();
    var kidItem = MovieFile(BigFile(Path.Combine(kids, "k.mkv"), 400000));
    var mainItem = MovieFile(BigFile(Path.Combine(dataB, "m.mkv"), 400000));
    var envB = MakeEnv(data: dataB, cfg: c => { c.ExcludedLibraryIds = idK; }, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return (object)new List<MediaBrowser.Model.Entities.VirtualFolderInfo>
        {
            new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = Guid.Empty.ToString(), Name = "main", Locations = new[] { dataB } },
            new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = idK, Name = "kids", Locations = new[] { kids } }
        };
        if (m.Name == "GetItemById" && a.Length > 0 && a[0] is Guid g) return g == kidItem.Id ? kidItem : (g == mainItem.Id ? mainItem : null);
        return null;
    });
    var httpK = MakeHttpContext(envB.Svc, "/Items/" + kidItem.Id, "DELETE", userId: envB.User.Id);
    var httpM = MakeHttpContext(envB.Svc, "/Items/" + mainItem.Id, "DELETE", userId: envB.User.Id);
    Check("S2b nested excluded -> native delete", Evaluate(envB.Svc, httpK, kidItem.Id.ToString()).Kind == "NotApplicable");
    Check("S2b sibling under covered root still archives", Evaluate(envB.Svc, httpM, mainItem.Id.ToString()).Kind == "Stub");
});

Test("S3 series delete batches all seasons: archive + already-archived + shared-file refusal (safety kept) + permission skip; container preserved", () =>
{
    var data = Path.Combine(tmpRoot, "s3-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show"; series.Path = showDir;
    var s1 = Guid.NewGuid(); var s2 = Guid.NewGuid();
    var eA = new FakeEpisode(); eA.Id = Guid.NewGuid(); eA.Name = "E1"; eA.ParentId = s1; eA.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var eB = new FakeEpisode(); eB.Id = Guid.NewGuid(); eB.Name = "E2"; eB.ParentId = s1; eB.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var eC = new FakeEpisode(); eC.Id = Guid.NewGuid(); eC.Name = "E3"; eC.ParentId = s2; eC.Path = BigFile(Path.Combine(showDir, "S02E01.mkv"), 120); WriteStub(eC.Path, "opPre");
    var eD = new FakeEpisode(); eD.Id = Guid.NewGuid(); eD.Name = "E4"; eD.ParentId = s2; eD.Path = BigFile(Path.Combine(showDir, "S02E02.mkv"), 400000);
    var eE = new FakeEpisode(); eE.Id = Guid.NewGuid(); eE.Name = "E5"; eE.ParentId = s2; eE.CanDeleteResult = false; eE.Path = BigFile(Path.Combine(showDir, "S02E03.mkv"), 400000);
    var eF = new FakeEpisode(); eF.Id = Guid.NewGuid(); eF.Name = "E6"; eF.ParentId = s2; eF.Path = eA.Path; // shares E1's file
    var children = new List<BaseItem> { eA, eB, eC, eD, eE, eF };
    var env = MakeEnv(item: series, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (arc, alr, pu3, sk3, fl3, pp3) = env.Svc.ArchiveContainer(series, Initiator.FromUser(env.User.Id.ToString()));
    Check("S3 nothing pending", pp3.Count == 0, string.Join(" | ", pp3));
    Check("S3 two archived", arc == 2, "a=" + arc);
    Check("S3 one already", alr == 1, "al=" + alr);
    Check("S3 permission skip", sk3.Any(s => s.Contains("E5") && s.Contains("cannot delete")), string.Join(" | ", sk3));
    Check("S3 shared twin deduplicated", sk3.Any(s => s.Contains("E6") && s.Contains("already handled")), string.Join(" | ", sk3));
    Check("S3 shared file refused by core", fl3.Count == 1 && fl3[0].Contains("E1") && fl3[0].Contains("shared"), string.Join(" | ", fl3));
    Check("S3 shared file untouched", new FileInfo(eA.Path).Length == 400000 && !StubFormat.Inspect(eA.Path).IsConfirmedStub);
    Check("S3 series dir preserved", Directory.Exists(showDir));
});

Test("S4 default mode with no folder list -> scope unresolved (fail closed; bulk blocked too)", () =>
{
    var data = Path.Combine(tmpRoot, "s4-" + Guid.NewGuid().ToString("N"));
    var mv = MovieFile(BigFile(Path.Combine(data, "m.mkv"), 400000));
    var env = MakeEnv(item: mv, data: data, libOverride: (m, a) => m.Name == "GetVirtualFolders" ? null
        : m.Name == "GetItemList" ? new List<BaseItem> { mv }
        : m.Name == "GetItemById" ? (a.Length > 0 && a[0] is Guid g && g == mv.Id ? mv : null) : null);
    var http = MakeHttpContext(env.Svc, "/Items/" + mv.Id, "DELETE", userId: env.User.Id);
    Check("S4 unresolved aborts (Indeterminate)", Evaluate(env.Svc, http, mv.Id.ToString()).Kind == "Indeterminate");
    Check("S4 file intact", File.Exists(mv.Path));
    var hBulk = MakeHttpContext(env.Svc, "/Items", "DELETE", queryIds: mv.Id.ToString(), userId: env.User.Id);
    Check("S4 bulk blocked too", BulkBlocked(env.Svc, hBulk).Count == 1);
});

Test("S5 every library excluded -> nothing covered (native delete stays normal)", () =>
{
    var data = Path.Combine(tmpRoot, "s5-" + Guid.NewGuid().ToString("N"));
    var id = Guid.NewGuid().ToString();
    var mv = MovieFile(BigFile(Path.Combine(data, "m.mkv"), 400000));
    var env = MakeEnv(item: mv, data: data, cfg: c => { c.ExcludedLibraryIds = id; }, libOverride: (m, a) =>
        m.Name == "GetVirtualFolders"
            ? (object)new List<MediaBrowser.Model.Entities.VirtualFolderInfo> { new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = id, Name = "only", Locations = new[] { data } } }
            : m.Name == "GetItemById" ? (a.Length > 0 && a[0] is Guid g && g == mv.Id ? mv : null) : null);
    var http = MakeHttpContext(env.Svc, "/Items/" + mv.Id, "DELETE", userId: env.User.Id);
    Check("S5 all excluded -> native", Evaluate(env.Svc, http, mv.Id.ToString()).Kind == "NotApplicable");
});

Test("S6 dashboard picker guards: no-flip empty allow-list, GUID-case-normalized ids, honest legacy wording", () =>
{
    string html = FindConfigPage();
    Check("S6 configPage located", html != null);
    if (html == null) return;
    Check("S6 empty allow-list cannot flip to all", html.Contains("aodLibAllowMode && ids.length === 0") && html.Contains("unchecking all keeps nothing covered"));
    Check("S6 ids normalized both sides", html.Contains("function aodNormId") && html.Contains("aodNormId(lib.ItemId || lib.Id)"));
    Check("S6 exclusions win even in allow mode", html.Contains("(!aodLibAllowMode || sel.indexOf(id) >= 0) && exc.indexOf(id) < 0"));
    Check("S6 legacy toggle wording honest", html.Contains("only used when Library coverage is switched off"));
});

Test("S7 batch reuses the authenticated user: unresolvable named identity FAILS CLOSED (never unrestricted)", () =>
{
    var data = Path.Combine(tmpRoot, "s7-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id; e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2 };
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (a0, al0, pu0, sk0, fl0, pp0) = env.Svc.ArchiveContainer(season, Initiator.FromUser(Guid.NewGuid().ToString()));
    Check("S7 unresolved user -> nothing archived", a0 == 0 && al0 == 0 && pp0.Count == 0 && sk0.Count == 0, "a=" + a0 + " sk=" + string.Join("|", sk0));
    Check("S7 unresolved user -> honest refusal", fl0.Count == 1 && fl0[0].Contains("could not be resolved") && fl0[0].Contains("refused"), string.Join(" | ", fl0));
    Check("S7 unresolved user -> files untouched", new FileInfo(e1.Path).Length == 400000 && new FileInfo(e2.Path).Length == 400000 && !StubFormat.Inspect(e1.Path).IsConfirmedStub);
    Check("S7 unresolved user -> no registry writes", env.Reg.Snapshot().Count == 0);
    var (a1, al1, pu1, sk1, fl1, pp1) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()));
    Check("S7 resolvable user -> both archived", a1 == 2 && fl1.Count == 0 && pp1.Count == 0, "a=" + a1 + " fl=" + string.Join(" | ", fl1));
    Check("S7 resolvable user -> stubs on disk", StubFormat.Inspect(e1.Path).IsConfirmedStub && StubFormat.Inspect(e2.Path).IsConfirmedStub);
});

Test("S8 per-child user-scoped access: every child goes through the user-scoped lookup + CanDelete; failures skip (never archive)", () =>
{
    var data = Path.Combine(tmpRoot, "s8-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id; e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000); // invisible to the user (scoped lookup -> null)
    var e3 = new FakeEpisode(); e3.Id = Guid.NewGuid(); e3.Name = "E3"; e3.ParentId = season.Id; e3.CanDeleteResult = false; e3.Path = BigFile(Path.Combine(showDir, "S01E03.mkv"), 400000);
    var e4 = new FakeEpisode(); e4.Id = Guid.NewGuid(); e4.Name = "E4"; e4.ParentId = season.Id; e4.CanDeleteThrows = true; e4.Path = BigFile(Path.Combine(showDir, "S01E04.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2, e3, e4 };
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") // user-scoped lookup: E2 is NOT accessible to the initiating user
            return a.Length > 0 && a[0] is Guid g && g != e2.Id ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (a, al, pu, sk, fl, pp) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()));
    Check("S8 only the fully-permitted child archived", a == 1 && fl.Count == 0 && pp.Count == 0 && StubFormat.Inspect(e1.Path).IsConfirmedStub, "a=" + a + " fl=" + string.Join("|", fl));
    Check("S8 user-invisible child skipped WITHOUT leaking its name", !sk.Any(s => s.Contains("E2")) && sk.Any(s => s.Contains("(inaccessible child)") && s.Contains("not accessible")), string.Join(" | ", sk));
    Check("S8 CanDelete=false skipped with reason", sk.Any(s => s.Contains("E3") && s.Contains("cannot delete")), string.Join(" | ", sk));
    Check("S8 CanDelete probe failure skipped, not archived", sk.Any(s => s.Contains("E4") && s.Contains("could not be verified")), string.Join(" | ", sk));
    Check("S8 protected files untouched", new FileInfo(e2.Path).Length == 400000 && new FileInfo(e3.Path).Length == 400000 && new FileInfo(e4.Path).Length == 400000);
});

Test("A user named like the old system sentinels is resolved as a user, never treated as one", () =>
{
    var data = Path.Combine(tmpRoot, "sent-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e3 = new FakeEpisode(); e3.Id = Guid.NewGuid(); e3.Name = "E3"; e3.ParentId = season.Id; e3.CanDeleteResult = false; e3.Path = BigFile(Path.Combine(showDir, "S01E03.mkv"), 400000);
    var children = new List<BaseItem> { e1, e3 };
    Func<MethodInfo, object[], object> libOv = (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    };
    // no user by that name: the batch FAILS CLOSED - the old string sentinel ran it unrestricted
    var env1 = MakeEnv(item: season, data: data, libOverride: libOv);
    var (a1, al1, pu1, sk1, fl1, pp1) = env1.Svc.ArchiveContainer(season, Initiator.FromUser("api-key"));
    Check("sentinel-named identity without a matching user refuses the batch (fail closed)", a1 == 0 && fl1.Count == 1 && fl1[0].Contains("could not be resolved") && !StubFormat.Inspect(e1.Path).IsConfirmedStub,
        "a=" + a1 + " fl=" + string.Join("|", fl1));
    // a user NAMED "api-key" exists: per-child delete rights are enforced against THAT user
    var env2 = MakeEnv(item: season, data: data, users: new[] { HU.NewUser("api-key") }, libOverride: libOv);
    var (a2, al2, pu2, sk2, fl2, pp2) = env2.Svc.ArchiveContainer(season, Initiator.FromUser("api-key"));
    Check("sentinel-named user is user-scoped: permitted child archived, CanDelete=false child skipped", a2 == 1 && StubFormat.Inspect(e1.Path).IsConfirmedStub && sk2.Any(s => s.Contains("E3") && s.Contains("cannot delete")),
        "a=" + a2 + " sk=" + string.Join("|", sk2) + " fl=" + string.Join("|", fl2));
    Check("sentinel-named user cannot delete the protected file", new FileInfo(e3.Path).Length == 400000 && !StubFormat.Inspect(e3.Path).IsConfirmedStub);
});

Test("S9 replaced-but-not-persisted stays honest: batch says persistence pending (file WAS replaced, never 'kept'); journal retained", () =>
{
    var data = Path.Combine(tmpRoot, "s9-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id; e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2 };
    var reg = new FailAfterSave(data) { FailFrom = 2 }; // 1st Save = pre-swap intent (ok), 2nd = post-swap commit (fails)
    var env = MakeEnv(item: season, data: data, reg: reg, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (a, al, pu, sk, fl, pp) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()));
    Check("S9 first child: archived + pending reported separately", a == 1 && pp.Count == 1 && pp[0].Contains("E1"), "a=" + a + " pp=" + string.Join("|", pp));
    Check("S9 pending wording honest (replaced, NOT kept, recovery)", pp.Count == 1 && pp[0].Contains("replaced") && pp[0].Contains("NOT kept") && pp[0].Contains("recovery"), string.Join(" | ", pp));
    Check("S9 pending file really is a stub on disk", StubFormat.Inspect(e1.Path).IsConfirmedStub && new FileInfo(e1.Path).Length < 400000);
    Check("S9 second child pre-swap failure stays untouched + honest", fl.Count == 1 && fl[0].Contains("E2") && fl[0].Contains("untouched") && new FileInfo(e2.Path).Length == 400000 && !StubFormat.Inspect(e2.Path).IsConfirmedStub, string.Join(" | ", fl));
    Check("S9 journal retained for recovery", Directory.GetFiles(data, "journal*").Length > 0);
    var data2 = Path.Combine(tmpRoot, "s9b-" + Guid.NewGuid().ToString("N"));
    var reg2 = new FailAfterSave(data2) { FailFrom = 2 };
    var mv = MovieFile(BigFile(Path.Combine(data2, "T", "T.mkv"), 400000));
    var env2 = MakeEnv(item: mv, data: data2, reg: reg2);
    var (ok, msg) = env2.Svc.StubItemCoreForUser(mv, Initiator.FromUser(env2.User.Id.ToString()));
    Check("S9 single-item core: ok + persist-pending marker + stub on disk", ok && StubService.IsPersistPending(msg) && StubFormat.Inspect(mv.Path).IsConfirmedStub, msg);
});

// ================= finding 5: missing stub is not restoration; indicators preserved =================
Test("MS1 repair preserves archive indicators for missing-stub entries (not restoration)", () =>
{
    var data = Path.Combine(tmpRoot, "ms1-" + Guid.NewGuid().ToString("N"));
    var item = MovieFile(BigFile(Path.Combine(data, "M.mkv"), 400000));
    var env = MakeEnv(item: item, data: data, persistResult: true);
    var (ok, msg) = env.Svc.StubItemCoreForUser(item, Initiator.FromUser(env.User.Id.ToString()));
    Check("MS1 setup archived", ok && StubFormat.Inspect(item.Path).IsConfirmedStub, msg);
    // simulate missing stub file: entry becomes missing, markers still on item
    env.Reg.Mutate(item.Id.ToString(), e => e.State = "missing");
    env.Reg.Save();
    item.Name = "T [Archived]"; // ensure markers present
    if (item.Tags == null || !item.Tags.Any(t => string.Equals(t, "Archived", StringComparison.OrdinalIgnoreCase)))
        item.Tags = (item.Tags ?? Array.Empty<string>()).Concat(new[] { "Archived" }).ToArray();
    var r = env.Svc.RepairIndicators();
    Check("MS1 markers preserved for missing entry", item.Name.EndsWith(" [Archived]") && (item.Tags ?? Array.Empty<string>()).Any(t => string.Equals(t, "Archived", StringComparison.OrdinalIgnoreCase)), item.Name + " tags=" + string.Join(",", item.Tags ?? Array.Empty<string>()));
    // verified restoration clears markers
    env.Reg.Mutate(item.Id.ToString(), e => e.State = "restored");
    env.Reg.Save();
    var r2 = env.Svc.RepairIndicators();
    Check("MS1 restored entry gets markers stripped", !item.Name.EndsWith(" [Archived]"), item.Name);
});
// ================= finding 3: failed metadata persist must not record TagAdded ownership =================
Test("RP10 failed metadata persist must not record TagAdded ownership", () =>
{
    var data = Path.Combine(tmpRoot, "rp10-" + Guid.NewGuid().ToString("N"));
    var item = MovieFile(BigFile(Path.Combine(data, "M.mkv"), 400000));
    var env = MakeEnv(item: item, data: data, persistResult: true);
    env.Svc.StubItemCoreForUser(item, Initiator.FromUser(env.User.Id.ToString()));
    // simulate: tag missing in metadata and ownership not yet recorded
    item.Tags = Array.Empty<string>();
    env.Reg.Mutate(item.Id.ToString(), e => e.TagAdded = false);
    env.Reg.Save();
    // ApplyMarkers runs but metadata persist fails
    TestStubService.PersistPinned = false;
    env.Svc.RepairIndicators(); // calls ApplyMarkers on stubbed leaf
    var ent = env.Reg.FindByItem(item.Id.ToString());
    Check("RP10 TagAdded not recorded when persist failed", ent != null && !ent.TagAdded, ent == null ? "null" : "TagAdded=" + ent.TagAdded);
    // user later adds their own Archived tag; restore/strip must not remove it
    TestStubService.PersistPinned = true;
    item.Tags = new[] { "Archived" };
    env.Reg.Mutate(item.Id.ToString(), e => { e.State = "restored"; e.ApplyPending = false; e.MarkersPending = false; });
    env.Reg.Save();
    env.Svc.RepairIndicators(); // restored entry -> StripMarkers
    Check("RP10 user-authored Archived tag preserved after restore/strip", item.Tags != null && item.Tags.Any(t => string.Equals(t, "Archived", StringComparison.OrdinalIgnoreCase)), item.Tags == null ? "null" : string.Join(",", item.Tags));
});
Test("RP10b same-session retry after failed persist records tag ownership and allows clean restore", () =>
{
    var data = Path.Combine(tmpRoot, "rp10b-" + Guid.NewGuid().ToString("N"));
    var item = MovieFile(BigFile(Path.Combine(data, "M.mkv"), 400000));
    var env = MakeEnv(item: item, data: data, persistResult: true);
    env.Svc.StubItemCoreForUser(item, Initiator.FromUser(env.User.Id.ToString()));
    // force a re-apply path: tag missing, ownership not recorded
    item.Tags = Array.Empty<string>();
    env.Reg.Mutate(item.Id.ToString(), e => { e.TagAdded = false; e.ApplyPending = false; });
    env.Reg.Save();
    // pass 1: apply adds tag in memory but metadata persist fails -> ownership must NOT be recorded yet
    TestStubService.PersistPinned = false;
    env.Svc.RepairIndicators();
    var mid = env.Reg.FindByItem(item.Id.ToString());
    Check("RP10b ownership not recorded on failed persist", mid != null && !mid.TagAdded, mid == null ? "null" : "TagAdded=" + mid.TagAdded);
    Check("RP10b tag still present in memory after failed persist", item.Tags != null && item.Tags.Any(t => string.Equals(t, "Archived", StringComparison.OrdinalIgnoreCase)), item.Tags == null ? "null" : string.Join(",", item.Tags));
    // pass 2 (same session, same item object): persist succeeds -> ownership must be recorded now
    TestStubService.PersistPinned = true;
    env.Svc.RepairIndicators();
    var after = env.Reg.FindByItem(item.Id.ToString());
    Check("RP10b same-session retry records ownership", after != null && after.TagAdded, after == null ? "null" : "TagAdded=" + after.TagAdded);
    // restore: plugin-owned tag must be removed (no stale tag)
    env.Reg.Mutate(item.Id.ToString(), e => { e.State = "restored"; e.ApplyPending = false; e.MarkersPending = false; });
    env.Reg.Save();
    env.Svc.RepairIndicators();
    Check("RP10b owned tag removed on restore", item.Tags == null || !item.Tags.Any(t => string.Equals(t, "Archived", StringComparison.OrdinalIgnoreCase)), item.Tags == null ? "null" : string.Join(",", item.Tags));
});
// ================= finding 4: RepairIndicators isolates per-item exceptions =================
Test("RP11 repair isolates per-item exception and continues to next item", () =>
{
    var data = Path.Combine(tmpRoot, "rp11-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    // first: restored entry whose item throws during StripMarkers (exception-injection)
    var bad = new ThrowingImageInfosMovie { Throw = true };
    bad.Id = Guid.NewGuid(); bad.Name = "Bad [Archived]"; bad.Path = BigFile(Path.Combine(data, "Bad.mkv"), 400000);
    bad.Tags = new[] { "Archived" };
    bad.Overview = StubService.OverviewNotice;
    // second: stubbed entry that should still be repaired
    var good = MovieFile(Path.Combine(data, "Good.mkv"), "Good");
    WriteStub(good.Path, "op-rp11-good");
    var env = MakeEnv(item: bad, data: data, persistResult: true, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return new List<BaseItem> { bad, good };
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)(g == bad.Id ? bad : g == good.Id ? good : null) : null;
        return null;
    });
    env.Reg.Put(new StubEntry { ItemId = bad.Id.ToString(), Path = bad.Path, State = "restored", Kind = "movie", Title = "Bad" });
    env.Reg.Put(new StubEntry { ItemId = good.Id.ToString(), Path = good.Path, State = "stubbed", Kind = "movie", Title = "Good", StubbedAt = DateTime.UtcNow.ToString("o"), OpId = "op-rp11-good" });
    env.Reg.Save();
    good.Name = "Good"; // missing marker so repair should apply it
    var r = env.Svc.RepairIndicators();
    Check("RP11 bad item counted as unresolved, good item repaired", r.Unresolved >= 1 && r.Repaired >= 1, "unresolved=" + r.Unresolved + " repaired=" + r.Repaired + " checked=" + r.Checked + " msg=" + r.Message);
    Check("RP11 good item markers applied despite bad item exception", good.Name.EndsWith(" [Archived]"), good.Name);
    CheckRepairMsg("RP11", r);
});
// ================= finding 2: container strip persist failure retains sidecar/claims for retry =================
Test("CONT12 failed strip persist retains container sidecar and retries (same session + restart)", () =>
{
    var data = Path.Combine(tmpRoot, "cont12-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show"; series.Path = showDir;
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var children = new List<BaseItem> { e1 };
    EventHandler<ItemChangeEventArgs> upd = null;
    var env = MakeEnv(item: e1, data: data, persistResult: true, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { upd = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    Check("CONT12 setup archived", env.Svc.StubItemCore(e1).ok && File.Exists(CTSidecar(data, season)) && File.Exists(CTSidecar(data, series)));
    // restore episode but make metadata persist fail -> container strip must keep sidecar
    BigFile(e1.Path);
    TestStubService.PersistPinned = false;
    upd?.Invoke(null, new ItemChangeEventArgs { Item = e1 });
    Check("CONT12 sidecar retained after failed strip persist (restart proof)", File.Exists(CTSidecar(data, season)), "season sidecar missing");
    // same-session retry: persist succeeds now, repair should clean up
    TestStubService.PersistPinned = true;
    env.Reg.Mutate(e1.Id.ToString(), e => e.State = "restored"); env.Reg.Save(); // ensure not fully archived
    env.Svc.RepairIndicators();
    Check("CONT12 same-session retry clears sidecar once persist succeeds", !File.Exists(CTSidecar(data, season)) && season.Name == "Season 1", "name=" + season.Name + " sidecar=" + File.Exists(CTSidecar(data, season)));
    // restart case: fresh service sees sidecar on disk and strips DB-still-marked container
    var data2 = Path.Combine(tmpRoot, "cont12r-" + Guid.NewGuid().ToString("N"));
    var showDir2 = Path.Combine(data2, "Show"); Directory.CreateDirectory(showDir2);
    var series2 = new FakeSeries(); series2.Id = Guid.NewGuid(); series2.Name = "Show [Archived]"; series2.Path = showDir2; series2.Overview = StubService.OverviewNotice; series2.Tags = new[] { StubService.ArchiveTag };
    var season2 = new FakeSeason(); season2.Id = Guid.NewGuid(); season2.Name = "Season 1 [Archived]"; season2.ParentId = series2.Id; season2.Path = showDir2; season2.Overview = StubService.OverviewNotice; season2.Tags = new[] { StubService.ArchiveTag };
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E1"; e2.ParentId = season2.Id; e2.SeriesId = series2.Id; e2.Path = BigFile(Path.Combine(showDir2, "S01E01.mkv"), 400000);
    var children2 = new List<BaseItem> { e2 };
    // sidecar proves plugin ownership
    File.WriteAllText(CTSidecar(data2, season2), "name notice tag");
    File.WriteAllText(CTSidecar(data2, series2), "name notice tag");
    EventHandler<ItemChangeEventArgs> upd2 = null;
    var env2 = MakeEnv(item: e2, data: data2, persistResult: true, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { upd2 = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data2);
        if (m.Name == "GetItemList") return children2;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series2, season2, e2 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    upd2?.Invoke(null, new ItemChangeEventArgs { Item = season2 });
    Check("CONT12 restart retry strips markers and removes sidecar", season2.Name == "Season 1" && !CTHasTag(season2) && !File.Exists(CTSidecar(data2, season2)), "name=" + season2.Name + " tagged=" + CTHasTag(season2) + " sidecar=" + File.Exists(CTSidecar(data2, season2)));
});

// ================= finding: deferred container strip when the LAST archived episode restores =================
Test("CONT13 deferred container strip after the last archived episode restores: restart heals via the ownership sidecar", () =>
{
    var data = Path.Combine(tmpRoot, "cont13-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show";
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var children = new List<BaseItem> { e1 };
    List<BaseItem> All() => new() { series, season, e1 };
    EventHandler<ItemChangeEventArgs> captured = null;
    var env = MakeEnv(item: e1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { captured = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)All().FirstOrDefault(x => x.Id == g) : null;
        return null;
    }, svcFactory: (l, u2, us, rg, se, lg) => new BlockingPersistStubService(l, u2, us, rg, se, lg));
    var svc = (BlockingPersistStubService)env.Svc;
    Check("CONT13 archived", svc.StubItemCore(e1).ok);
    Check("CONT13 season marked", season.Name == "Season 1 [Archived]", season.Name);
    // Command-side apply holds the season's gate (persist blocked) ...
    season.Name = "Season 1"; // in-memory overwrite: the command apply has work to do
    svc.Block = true;
    var release = new System.Threading.ManualResetEventSlim(false); svc.Release = release;
    var inPersist = new System.Threading.ManualResetEventSlim(false); svc.InPersist = inPersist;
    var x = System.Threading.Tasks.Task.Run(() => InvokePriv(env.Svc, "ApplyMarkers", season, false));
    Check("CONT13 command holds the gate", inPersist.Wait(5000));
    // ... and the LAST archived episode restores under contention: the container strip
    // defers, and a container has no registry entry that could record the deferral.
    BigFile(e1.Path); // real file back at the recorded path
    var done = new System.Threading.ManualResetEventSlim(false);
    System.Threading.ThreadPool.QueueUserWorkItem(_ =>
    {
        try { captured?.Invoke(null, new ItemChangeEventArgs { Item = e1 }); }
        finally { done.Set(); }
    });
    Check("CONT13 restore handler returned (no block)", done.Wait(5000));
    release.Set(); svc.Block = false;
    try { x.Wait(5000); } catch (Exception ex) { Console.WriteLine("CONT13 x: " + ex.Message); }
    Check("CONT13 series stripped by the walk (its gate was free)", series.Name == "Show", series.Name);
    // Deferral premise: the container strip was deferred under gate contention and
    // recorded NOTHING (containers carry no registry entry) - the season must still be
    // stale here, or the restart check below would pass without the sidecar path.
    Check("CONT13 season still stale pre-restart (deferral premise)", season.Name == "Season 1 [Archived]" && File.Exists(CTSidecar(data, season)), "name=" + season.Name + " sidecar=" + File.Exists(CTSidecar(data, season)));
    // Restart: the startup self-heal must revisit the container through its ownership
    // sidecar - no episode event can ever come again (the last episode is restored).
    var env2 = MakeEnv(item: e1, data: data, reg: env.Reg, persistResult: true, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)All().FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    _ = env2.Svc;
    Check("CONT13 restart healed the stale container", season.Name == "Season 1" && !CTHasTag(season) && !File.Exists(CTSidecar(data, season)), "name=" + season.Name + " sidecar=" + File.Exists(CTSidecar(data, season)));
});

Test("CONT14 deferred container strip after the last archived episode restores: the repair pass heals via the ownership sidecar", () =>
{
    var data = Path.Combine(tmpRoot, "cont14-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show";
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var children = new List<BaseItem> { e1 };
    List<BaseItem> All() => new() { series, season, e1 };
    EventHandler<ItemChangeEventArgs> captured = null;
    var env = MakeEnv(item: e1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { captured = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)All().FirstOrDefault(x => x.Id == g) : null;
        return null;
    }, svcFactory: (l, u2, us, rg, se, lg) => new BlockingPersistStubService(l, u2, us, rg, se, lg));
    var svc = (BlockingPersistStubService)env.Svc;
    Check("CONT14 archived", svc.StubItemCore(e1).ok);
    Check("CONT14 season marked", season.Name == "Season 1 [Archived]", season.Name);
    season.Name = "Season 1";
    svc.Block = true;
    var release = new System.Threading.ManualResetEventSlim(false); svc.Release = release;
    var inPersist = new System.Threading.ManualResetEventSlim(false); svc.InPersist = inPersist;
    var x = System.Threading.Tasks.Task.Run(() => InvokePriv(env.Svc, "ApplyMarkers", season, false));
    Check("CONT14 command holds the gate", inPersist.Wait(5000));
    BigFile(e1.Path);
    var done = new System.Threading.ManualResetEventSlim(false);
    System.Threading.ThreadPool.QueueUserWorkItem(_ =>
    {
        try { captured?.Invoke(null, new ItemChangeEventArgs { Item = e1 }); }
        finally { done.Set(); }
    });
    Check("CONT14 restore handler returned (no block)", done.Wait(5000));
    release.Set(); svc.Block = false;
    try { x.Wait(5000); } catch (Exception ex) { Console.WriteLine("CONT14 x: " + ex.Message); }
    Check("CONT14 series stripped by the walk", series.Name == "Show", series.Name);
    // Deferral premise: same as CONT13 - the season must still be stale before the
    // repair pass, or the heal check below would pass without the sidecar path.
    Check("CONT14 season still stale pre-repair (deferral premise)", season.Name == "Season 1 [Archived]" && File.Exists(CTSidecar(data, season)), "name=" + season.Name + " sidecar=" + File.Exists(CTSidecar(data, season)));
    // No further episode event will ever come: the manual repair pass must find the
    // container through its ownership sidecar and strip it.
    var r = env.Svc.RepairIndicators();
    Check("CONT14 repair healed the stale container", season.Name == "Season 1" && !CTHasTag(season) && !File.Exists(CTSidecar(data, season)), "name=" + season.Name + " msg=" + r.Message);
});
// ================= finding 1: initial registry-save failure rolls back in-memory state =================
Test("RG1 initial registry save failure restores previous in-memory entry and retries without restart", () =>
{
    var data = Path.Combine(tmpRoot, "rg1-" + Guid.NewGuid().ToString("N"));
    var item = MovieFile(BigFile(Path.Combine(data, "M", "M.mkv"), 400000));
    var reg = new FailAfterSave(data) { FailFrom = int.MaxValue };
    var env = MakeEnv(item: item, data: data, reg: reg);
    var prev = new StubEntry { ItemId = item.Id.ToString(), Path = item.Path, State = "restored", Kind = "movie", Title = item.Name, StubbedAt = DateTime.UtcNow.AddDays(-2).ToString("o") };
    reg.Put(prev); reg.Save();
    reg.FailFrom = reg.SaveCalls + 1; // fail the next save (pre-swap intent)
    var (ok, msg) = env.Svc.StubItemCoreForUser(item, Initiator.FromUser(env.User.Id.ToString()));
    Check("RG1 archive fails honestly", !ok && msg.Contains("Registry save failed"), msg);
    Check("RG1 original media untouched", File.Exists(item.Path) && !StubFormat.Inspect(item.Path).IsConfirmedStub && new FileInfo(item.Path).Length == 400000);
    var j = System.IO.Directory.GetFiles(data, "journal.json*").Where(n => !n.Contains(".corrupt-")).ToList();
    var jEmpty = j.Count == 0 || j.All(p => (System.IO.File.ReadAllText(p).Trim() == "[]" || System.IO.File.ReadAllText(p).Trim().Length == 0));
    Check("RG1 journal cleaned up", jEmpty, "journal files: " + string.Join(",", j.Select(System.IO.Path.GetFileName)));
    var after = reg.FindByItem(item.Id.ToString());
    Check("RG1 previous in-memory entry restored", after != null && after.State == "restored" && after.Title == item.Name, after == null ? "null" : after.State);
    reg.FailFrom = int.MaxValue;
    var (ok2, msg2) = env.Svc.StubItemCoreForUser(item, Initiator.FromUser(env.User.Id.ToString()));
    Check("RG1 immediate retry succeeds without restart", ok2 && StubFormat.Inspect(item.Path).IsConfirmedStub, msg2);
    var after2 = reg.FindByItem(item.Id.ToString());
    Check("RG1 retry committed stubbed entry", after2 != null && after2.State == "stubbed", after2 == null ? "null" : after2.State);
});
// ================= final checks: unarchive search+retry, ambiguity-safe reconcile, journal refusals =================
Test("U1 unarchive presses the TARGETED Radarr search when configured", () =>
{
    var data = Path.Combine(tmpRoot, "u1-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var calls = new List<string>();
    var env = MakeEnv(item: item, data: data, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.TriggerSearchOnUnstub = true; });
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        var b = req.Content == null ? "" : req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        calls.Add(m + " " + q + " " + b);
        if (m == "GET" && q == "/api/v3/movie") return ArrOk("[{\"id\":7,\"movieFile\":{\"path\":\"" + pth.Replace('\\', '/') + "\"}}]");
        if (m == "GET" && q.StartsWith("/api/v3/movie/7")) return ArrOk("{\"id\":7,\"monitored\":false}");
        if (m == "PUT") return ArrOk("{\"id\":7}");
        if (m == "POST") return ArrOk("{\"id\":1}");
        return ArrOk("[]");
    };
    env.Svc.StubItemCore(item);
    calls.Clear();
    var (ok, msg) = env.Svc.UnstubItem(item.Id.ToString(), true);
    Check("U1 unstub ok", ok, msg);
    var put = calls.FirstOrDefault(c => c.StartsWith("PUT"));
    var cmd = calls.FirstOrDefault(c => c.StartsWith("POST"));
    Check("U1 re-marked monitored", put != null && put.Contains("/api/v3/movie/7") && put.Contains("\"monitored\":true"), put);
    Check("U1 targeted MoviesSearch with movieIds", cmd != null && cmd.Contains("MoviesSearch") && cmd.Contains("\"movieIds\":[7]"), cmd);
});
Test("U2 unarchive presses the TARGETED Sonarr search when configured", () =>
{
    var (env, calls, ep) = SonarrEnv(false, c => c.TriggerSearchOnUnstub = true);
    env.Svc.StubItemCore(ep);
    calls.Clear();
    var (ok, msg) = env.Svc.UnstubItem(ep.Id.ToString(), true);
    Check("U2 unstub ok", ok, msg);
    var put = calls.FirstOrDefault(c => c.StartsWith("PUT"));
    var cmd = calls.FirstOrDefault(c => c.StartsWith("POST"));
    Check("U2 episode re-marked monitored", put != null && put.Contains("/api/v3/episode/11") && put.Contains("\"monitored\":true"), put);
    Check("U2 targeted EpisodeSearch with episodeIds", cmd != null && cmd.Contains("EpisodeSearch") && cmd.Contains("\"episodeIds\":[11]"), cmd);
});
Test("U3 unarchive with failing provider side is retryable (placeholder removal stands, retry re-runs provider)", () =>
{
    var data = Path.Combine(tmpRoot, "u3-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var puts = 0;
    var failNextPut = false;
    var env = MakeEnv(item: item, data: data, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        if (m == "GET" && q == "/api/v3/movie") return ArrOk("[{\"id\":7,\"movieFile\":{\"path\":\"" + pth.Replace('\\', '/') + "\"}}]");
        if (m == "GET" && q.StartsWith("/api/v3/movie/7")) return ArrOk("{\"id\":7,\"monitored\":false}");
        if (m == "PUT") { puts++; if (failNextPut) { failNextPut = false; return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError); } return ArrOk("{\"id\":7}"); }
        return ArrOk("[]");
    };
    env.Svc.StubItemCore(item); // stub-time unmonitor PUT succeeds (UnmonitorOnStub default)
    failNextPut = true;          // simulated outage: the NEXT put (the unarchive re-mark) fails
    var (ok1, msg1) = env.Svc.UnstubItem(item.Id.ToString(), true);
    Check("U3 removal succeeded despite provider failure", ok1 && msg1.Contains("retry"), msg1);
    Check("U3 state awaits restoration", env.Reg.FindByItem(item.Id.ToString()).State == "awaiting-restoration");
    var (ok2, msg2) = env.Svc.UnstubItem(item.Id.ToString(), true); // retry once the outage is over
    Check("U3 retry accepted", ok2, msg2);
    Check("U3 retry re-marked monitored", puts >= 2);
});
Test("U4 unarchive retry recognizes a real file that landed meanwhile (no restart)", () =>
{
    var data = Path.Combine(tmpRoot, "u4-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data);
    env.Svc.StubItemCore(item);
    env.Svc.UnstubItem(item.Id.ToString(), false);
    File.WriteAllBytes(pth, new byte[400000]); // provider/manual restore lands
    var (ok, msg) = env.Svc.UnstubItem(item.Id.ToString(), true); // retry call notices it
    Check("U4 retry reports restoration", ok && msg.Contains("restored"), msg);
    Check("U4 state restored + markers cleared", env.Reg.FindByItem(item.Id.ToString()).State == "restored" && item.Name == "T", item.Name);
});
Test("U5 unarchive default: re-mark only, never a search", () =>
{
    var (env, calls, ep) = SonarrEnv(false);
    env.Svc.StubItemCore(ep);
    calls.Clear();
    env.Svc.UnstubItem(ep.Id.ToString(), true);
    Check("U5 targeted search pressed by default", calls.Any(c => c.StartsWith("POST")), string.Join(" | ", calls));
    var (env2, calls2, ep2) = SonarrEnv(false, c => c.TriggerSearchOnUnstub = false);
    env2.Svc.StubItemCore(ep2);
    calls2.Clear();
    env2.Svc.UnstubItem(ep2.Id.ToString(), true);
    Check("U5 explicit off = re-mark only, no search", !calls2.Any(c => c.StartsWith("POST")), string.Join(" | ", calls2));
});
Test("A1 ambiguous/unreadable file at the path is NEVER treated as restored", () =>
{
    var data = Path.Combine(tmpRoot, "a1-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data);
    env.Svc.StubItemCore(item);
    env.Svc.UnstubItem(item.Id.ToString(), false);
    // small unsigned file: StubFormat calls it Ambiguous (could be a legit short video,
    // could be a partially written download) - not a verified restoration
    File.WriteAllBytes(pth, new byte[1000]);
    env.Svc.Reconcile();
    Check("A1 awaiting state kept on ambiguous file", env.Reg.FindByItem(item.Id.ToString()).State == "awaiting-restoration");
    Check("A1 markers kept on ambiguous file", item.Name.EndsWith(" [Archived]"), item.Name);
    // and a stubbed entry with an ambiguous file stays stubbed, never "restored"/"missing"
    var data2 = Path.Combine(tmpRoot, "a1b-" + Guid.NewGuid().ToString("N"));
    var pth2 = BigFile(Path.Combine(data2, "T.mkv"), 400000);
    var item2 = MovieFile(pth2);
    var env2 = MakeEnv(item: item2, data: data2);
    env2.Svc.StubItemCore(item2);
    File.WriteAllBytes(pth2, new byte[1000]); // somehow replaced by an unsigned small file
    env2.Svc.Reconcile();
    Check("A1b stubbed + ambiguous stays stubbed", env2.Reg.FindByItem(item2.Id.ToString()).State == "stubbed");
});
Test("A2 restoration markers clear WITHOUT a restart (reconcile on demand)", () =>
{
    var data = Path.Combine(tmpRoot, "a2-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data);
    env.Svc.StubItemCore(item);
    env.Svc.PurgeItem(item.Id.ToString());
    env.Svc.Reacquire(item.Id.ToString());
    File.WriteAllBytes(pth, new byte[400000]); // provider delivers
    env.Svc.Reconcile();                      // same instance - no restart anywhere
    Check("A2 restored on demand", env.Reg.FindByItem(item.Id.ToString()).State == "restored");
    Check("A2 markers cleared on demand", item.Name == "T" && !item.Overview.StartsWith(StubService.OverviewNotice), item.Name);
});
Test("A3 dashboard List reconciles first (fresh view, markers clear on refresh)", () =>
{
    var data = Path.Combine(tmpRoot, "a3-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T", "T.mkv"), 400000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data);
    env.Svc.StubItemCore(item);
    env.Svc.UnstubItem(item.Id.ToString(), false);
    File.WriteAllBytes(pth, new byte[400000]);
    var ctl = new StubController(env.Svc, env.Reg, LoggerFor<StubController>());
    var res = ctl.List();
    // ActionResult<T> is invariant: the controller's Ok(...) comes back WRAPPED in an
    // ActionResult<object> (compiler-inserted op_Implicit) - unwrap to assert the payload
    // ActionResult<T> is invariant: Ok(...) comes back wrapped (Result field carries the
    // ObjectResult; Value is the T payload) - unwrap before asserting
    var wrapped = res as Microsoft.AspNetCore.Mvc.ActionResult<object>;
    object inner = res;
    if (wrapped != null)
        foreach (var f in wrapped.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            if (f.GetValue(wrapped) is Microsoft.AspNetCore.Mvc.IActionResult ir) { inner = ir; break; }
    Check("A3 list ok", inner is Microsoft.AspNetCore.Mvc.OkObjectResult, inner?.GetType().FullName ?? "null");
    Check("A3 list reconciled: restored", env.Reg.FindByItem(item.Id.ToString()).State == "restored");
    Check("A3 list reconciled: markers cleared", item.Name == "T", item.Name);
});
Test("J4 journal mutations refuse locked-out state (no fresh journal written)", () =>
{
    var data = Path.Combine(tmpRoot, "j4-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    File.WriteAllText(Path.Combine(data, "journal.json"), "{ broken");
    StubJournal.Load(data, out _); // quarantines + locks
    Check("J4 locked out", StubJournal.IsLockedOut(data));
    Check("J4 Upsert refused", !StubJournal.Upsert(data, new JournalEntry { OpId = "opZ" }));
    Check("J4 no fresh journal after refused Upsert", !File.Exists(Path.Combine(data, "journal.json")));
    StubJournal.Remove(data, "opZ");
    Check("J4 no fresh journal after refused Remove", !File.Exists(Path.Combine(data, "journal.json")));
});
Test("J5 journal Write quarantines a corrupt existing file instead of overwriting it", () =>
{
    var data = Path.Combine(tmpRoot, "j5-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var jf = Path.Combine(data, "journal.json");
    File.WriteAllText(jf, "[{\"OpId\":\"opKeep\", broken");
    Check("J5 Write refused on corrupt existing", !StubJournal.Write(data, new List<JournalEntry> { new JournalEntry { OpId = "opNew" } }));
    Check("J5 corrupt bytes preserved", Directory.GetFiles(data, "journal.json.corrupt-*").Length == 1 && File.ReadAllText(Directory.GetFiles(data, "journal.json.corrupt-*")[0]).Contains("opKeep"));
    Check("J5 lockout set by the mutation itself", StubJournal.IsLockedOut(data));
    Check("J5 nothing overwritten", !File.Exists(jf));
});
Test("H17 dashboard exposes unarchive search toggle + retry button", () =>
{
    string html = FindConfigPage();
    Check("H17 page found", html != null);
    Check("H17 TriggerSearchOnUnstub checkbox", html != null && html.Contains("name=\"TriggerSearchOnUnstub\""));
    Check("H17 retry button for awaiting-restoration", html != null && html.Contains("Retry unarchive") && html.Contains("awaiting-restoration"));
});

Directory.Delete(tmpRoot, true);
Test("H18 13-style username NameIdentifier still resolves the caller (no fall-through delete)", () =>
{
    var item = MovieFile(BigFile(Path.Combine(MakeEnv().Data, "h18.mkv"), 400000));
    var e2 = MakeEnv(item: item);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id, nameIdOnly: true);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("H18 Stub verdict", v.Kind == "Stub", v.Kind + " " + v.Message);
});
Test("H19 unknown username in NameIdentifier falls through (core 401/404 as without Archive on Delete)", () =>
{
    var item = MovieFile(BigFile(Path.Combine(MakeEnv().Data, "h19.mkv"), 400000));
    var e2 = MakeEnv(item: item);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id, userName: "ghost", nameIdOnly: true);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("H19 NotApplicable", v.Kind == "NotApplicable", v.Kind);
    Check("H19 file intact", File.Exists(item.Path));
});
// ---- ARCHIVED picture badge (StubBadge) ----
{
    var df = Path.Combine(Path.GetTempPath(), "aod-badge-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(df);
    var id = Guid.NewGuid().ToString("N");
    byte[] src;
    using (var b = new SkiaSharp.SKBitmap(200, 120))
    {
        b.Erase(SkiaSharp.SKColors.Blue);
        using var img = SkiaSharp.SKImage.FromBitmap(b);
        using var d = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        src = d.ToArray();
    }
    byte[] badged = StubBadge.Composite(src);
    Check("badge: png composite encodes", badged.Length > 0 && badged[0] == 0x89 && badged[1] == 0x50);
    using (var orig = SkiaSharp.SKBitmap.Decode(src))
    using (var res = SkiaSharp.SKBitmap.Decode(badged))
    {
        Check("badge: dims preserved", res != null && res.Width == orig.Width && res.Height == orig.Height);
        // the veil darkens the WHOLE picture: blue 255 -> ~165 everywhere outside the pill
        var veiledBlue = (int)Math.Round(255 * (1 - StubBadge.VeilAlpha / 255.0));
        var corner = res.GetPixel(orig.Width - 6, orig.Height - 6);
        var topleft = res.GetPixel(6, 6);
        Check("badge: veil darkens the surround (corners included)", corner.Red < 60 && corner.Blue > veiledBlue - 25 && corner.Blue < veiledBlue + 25 && topleft.Blue > veiledBlue - 25 && topleft.Blue < veiledBlue + 25, "corner B=" + corner.Blue + " topleft B=" + topleft.Blue + " veiled~" + veiledBlue);
        // pill at the exact CENTER: dark fill over the veiled picture + white glyphs
        var darkSeen = 0; var whiteSeen = 0;
        for (var x = orig.Width / 2 - 70; x <= orig.Width / 2 + 70; x += 2)
            for (var y = orig.Height / 2 - 14; y <= orig.Height / 2 + 14; y += 2)
            {
                var px = res.GetPixel(x, y);
                if (px.Red < 80 && px.Green < 80 && px.Blue < 80) darkSeen++;
                if (px.Red > 200 && px.Green > 200 && px.Blue > 200) whiteSeen++;
            }
        Check("badge: dark pill painted at the center", darkSeen > 20, "dark=" + darkSeen);
        Check("badge: white ARCHIVED text painted", whiteSeen > 5, "white=" + whiteSeen);
        // the old bottom-right spot is veiled background only - the badge moved to the center
        var oldSpot = res.GetPixel(orig.Width - 12, orig.Height - 12);
        Check("badge: no pill at the old bottom-right spot", oldSpot.Blue > veiledBlue - 25 && oldSpot.Blue < veiledBlue + 25, "spot B=" + oldSpot.Blue);
    }
    byte[] srcJpg;
    using (var b = new SkiaSharp.SKBitmap(64, 48))
    {
        b.Erase(SkiaSharp.SKColors.Red);
        using var img = SkiaSharp.SKImage.FromBitmap(b);
        using var d = img.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 90);
        srcJpg = d.ToArray();
    }
    var badgedJpg = StubBadge.Composite(srcJpg);
    Check("badge: jpeg stays jpeg", badgedJpg.Length > 3 && badgedJpg[0] == 0xFF && badgedJpg[1] == 0xD8);
    var threw = false;
    try { StubBadge.Composite(new byte[] { 1, 2, 3, 4, 5 }); } catch { threw = true; }
    Check("badge: garbage input refused", threw);
    Check("badge: IsBadgePath discriminates",
        StubBadge.IsBadgePath(df, StubBadge.BadgePathFor(df, id, "Primary", false)) &&
        !StubBadge.IsBadgePath(df, StubBadge.OrigPath(df, id, "Primary")) &&
        !StubBadge.IsBadgePath(df, @"M:\Movies\x\y.mkv") &&
        !StubBadge.IsBadgePath(null, StubBadge.BadgePathFor(df, id, "Primary", false)));
    Check("badge: path helpers live under data folder",
        StubBadge.ImagesFolder(df, id).StartsWith(Path.GetFullPath(Path.Combine(df, "images")), StringComparison.OrdinalIgnoreCase) &&
        StubBadge.ManifestPath(df, id).EndsWith("manifest.json", StringComparison.Ordinal));
    var entries = new List<StubBadgeManifestEntry> { new() { Type = "Primary", OrigPath = @"M:\a\b.jpg", BadgePath = StubBadge.BadgePathFor(df, id, "Primary", true) } };
    var round = Newtonsoft.Json.JsonConvert.DeserializeObject<List<StubBadgeManifestEntry>>(Newtonsoft.Json.JsonConvert.SerializeObject(entries));
    Check("badge: manifest round-trips", round.Count == 1 && round[0].Type == "Primary" && round[0].OrigPath == @"M:\a\b.jpg" && round[0].BadgePath == entries[0].BadgePath);
    try { Directory.Delete(df, true); } catch { }
}

// ================= optional Seerr integration (pure decision helpers) =================

Test("Seerr: status names + requestable rules (entity truth: only blocklisted refuses)", () =>
{
    Check("seerr: status names", SeerrClient.StatusName(1) == "unknown" && SeerrClient.StatusName(2) == "pending" && SeerrClient.StatusName(3) == "processing" && SeerrClient.StatusName(4) == "partially available" && SeerrClient.StatusName(5) == "available" && SeerrClient.StatusName(6) == "blocklisted" && SeerrClient.StatusName(7) == "deleted" && SeerrClient.StatusName(99) == "status 99");
    // server/entity/MediaRequest.ts: BLOCKLISTED -> 403; UNKNOWN/DELETED are re-armed
    // to PENDING by the request itself; AVAILABLE accepts re-requests (live-proven: 201).
    Check("seerr: requestable = every status except blocklisted", SeerrClient.IsRequestable(SeerrClient.MediaUnknown) && SeerrClient.IsRequestable(SeerrClient.MediaPending) && SeerrClient.IsRequestable(SeerrClient.MediaProcessing) && SeerrClient.IsRequestable(SeerrClient.MediaPartiallyAvailable) && SeerrClient.IsRequestable(SeerrClient.MediaAvailable) && !SeerrClient.IsRequestable(SeerrClient.MediaBlocklisted) && SeerrClient.IsRequestable(SeerrClient.MediaDeleted));
    Check("seerr: fail closed on missing/out-of-range status", !SeerrClient.IsRequestable(null) && !SeerrClient.IsRequestable(0) && !SeerrClient.IsRequestable(99));
});

Test("Seerr: live-request detection never duplicates", () =>
{
    List<Newtonsoft.Json.Linq.JObject> Ls(params string[] js) => js.Select(x => Newtonsoft.Json.Linq.JObject.Parse(x)).ToList();
    Check("seerr: no requests = no live request", !SeerrClient.HasLiveRequest(null) && !SeerrClient.HasLiveRequest(Ls()));
    Check("seerr: pending/approved count as live", SeerrClient.HasLiveRequest(Ls("{\"status\":1}")) && SeerrClient.HasLiveRequest(Ls("{\"status\":2}")));
    Check("seerr: declined/finished/completed do not (a completed past request never blocks a new one)", !SeerrClient.HasLiveRequest(Ls("{\"status\":3}")) && !SeerrClient.HasLiveRequest(Ls("{\"status\":3}", "{\"status\":4}")) && !SeerrClient.HasLiveRequest(Ls("{\"status\":5}")));
    Check("seerr: missing status counts as live (fail closed)", SeerrClient.HasLiveRequest(Ls("{}")));
});

Test("Seerr: id normalization + url resolution order", () =>
{
    Check("seerr: jellyfin id normalized (dashes, case)", SeerrClient.NormJellyfinId("A530D7F9-B804-6E22-AB13-A110BDD74B50") == "a530d7f9b8046e22ab13a110bdd74b50" && SeerrClient.NormJellyfinId(null) == "" && SeerrClient.NormJellyfinId("  ") == "");
    Check("seerr: explicit config beats moonfin hint", SeerrClient.ResolveSeerrUrl("http://cfg:1", "http://hint:2", true) == "http://cfg:1");
    Check("seerr: hint used only when moonfin seerr enabled", SeerrClient.ResolveSeerrUrl("", "http://hint:2", true) == "http://hint:2" && SeerrClient.ResolveSeerrUrl("  ", "http://hint:2", false) == null);
    Check("seerr: nothing resolvable = null", SeerrClient.ResolveSeerrUrl("", null, true) == null && SeerrClient.ResolveSeerrUrl(null, "  ", true) == null);
});

Test("Seerr: moonfin hint read is best effort, never throws", () =>
{
    var hintDir = Path.Combine(Path.GetTempPath(), "aod-seerr-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(hintDir);
    var hintFile = Path.Combine(hintDir, "Moonfin.Server.xml");
    File.WriteAllText(hintFile, "<PluginConfiguration><SeerrUrl>http://127.0.0.1:5055</SeerrUrl><SeerrEnabled>true</SeerrEnabled></PluginConfiguration>");
    var (hUrl, hOn) = SeerrClient.ReadMoonfinSeerrHint(new List<string> { Path.Combine(hintDir, "missing.xml"), hintFile });
    Check("seerr: first existing candidate wins", hUrl == "http://127.0.0.1:5055" && hOn);
    File.WriteAllText(hintFile, "<PluginConfiguration><SeerrUrl>http://x:9</SeerrUrl><SeerrEnabled>false</SeerrEnabled></PluginConfiguration>");
    var (hUrl2, hOn2) = SeerrClient.ReadMoonfinSeerrHint(new List<string> { hintFile });
    Check("seerr: disabled hint keeps url, blocks auto-use", hUrl2 == "http://x:9" && !hOn2 && SeerrClient.ResolveSeerrUrl("", hUrl2, hOn2) == null);
    File.WriteAllText(hintFile, "not xml at all <<<");
    var (hUrl3, hOn3) = SeerrClient.ReadMoonfinSeerrHint(new List<string> { hintFile });
    Check("seerr: garbage hint yields (null,false)", hUrl3 == null && !hOn3);
    var (hUrl4, hOn4) = SeerrClient.ReadMoonfinSeerrHint(new List<string>());
    Check("seerr: no candidates yields (null,false)", hUrl4 == null && !hOn4);
    try { Directory.Delete(hintDir, true); } catch { }
});

Test("Seerr: config defaults + settings page surface", () =>
{
    var sc = new PluginConfiguration();
    Check("seerr: fully off by default", !sc.SeerrEnabled && sc.SeerrUrl == "" && sc.SeerrApiKey == "");
    string html = FindConfigPage();
    html ??= "";
    Check("seerr: config page has enable/url/key fields", html.Contains("name=\"SeerrEnabled\"") && html.Contains("name=\"SeerrUrl\"") && html.Contains("name=\"SeerrApiKey\""));
    Check("seerr: page labels the fallback + no credential scraping", html.Contains("Optional media restoration fallback") && html.Contains("Never reads credentials"));
    Check("seerr: page covers TV/anime seasons + the whole-season caveat", html.Contains("by <b>SEASON</b>") && html.Contains("re-acquires the <b>ENTIRE season</b>"));
});

Test("Seerr: unified request payload (Seerr 3.x POST /api/v1/request)", () =>
{
    var jo = Newtonsoft.Json.Linq.JObject.Parse(SeerrClient.BuildRequestPayload("293863"));
    Check("seerr req: mediaType=movie, numeric mediaId, is4k=false",
        (string)jo["mediaType"] == "movie" && (int)jo["mediaId"] == 293863 && (bool)jo["is4k"] == false);
    var jo2 = Newtonsoft.Json.Linq.JObject.Parse(SeerrClient.BuildRequestPayload("abc-123"));
    Check("seerr req: non-numeric id stays a string", (string)jo2["mediaId"] == "abc-123");
});

// ================= maintenance (service level) =================

Test("badge restore rebuilds missing provider pictures, keeps stash until persisted", () =>
{
    foreach (var persistOk in new[] { false, true })
    {
        var tag = persistOk ? "persist-ok" : "persist-deferred";
        var data = Path.Combine(tmpRoot, "b162-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data);
        var art = Path.Combine(data, "art.png");
        using (var b = new SkiaSharp.SKBitmap(200, 120))
        {
            b.Erase(SkiaSharp.SKColors.Blue);
            using var img = SkiaSharp.SKImage.FromBitmap(b);
            using var d = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(art, d.ToArray());
        }
        var origBytes = File.ReadAllBytes(art);
        var movie = MovieFile(BigFile(Path.Combine(data, "f.mkv"), 400000), "Badged");
        movie.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = art, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
        var env = MakeEnv(item: movie, data: data, persistResult: persistOk);
        Check("badge162[" + tag + "] archive ok", env.Svc.StubItemCore(movie).ok);
        var folder = StubBadge.ImagesFolder(data, movie.Id.ToString());
        var badge = StubBadge.BadgePathFor(data, movie.Id.ToString(), "Primary", false);
        var stash = StubBadge.OrigPath(data, movie.Id.ToString(), "Primary");
        Check("badge162[" + tag + "] badge applied + stash written", File.Exists(badge) && File.Exists(stash) && string.Equals(movie.ImageInfos[0].Path, badge, StringComparison.Ordinal));
        var (ok1, m1) = env.Svc.UnstubItem(movie.Id.ToString());
        Check("badge162[" + tag + "] placeholder removed first", ok1 && EntryState(env.Reg, movie.Path) == "awaiting-restoration", m1);
        File.Delete(art); // provider image gone (cache wiped) - the stash is the only copy
        BigFile(movie.Path); // the provider brings the real file back
        var (ok, msg) = env.Svc.UnstubItem(movie.Id.ToString());
        Check("badge162[" + tag + "] retry restored", ok && (msg ?? "").Contains("restored"), msg);
        Check("badge162[" + tag + "] provider image rebuilt from stash", File.Exists(art) && File.ReadAllBytes(art).SequenceEqual(origBytes));
        Check("badge162[" + tag + "] image repointed to provider path", string.Equals(movie.ImageInfos[0].Path, art, StringComparison.Ordinal));
        if (persistOk) Check("badge162[" + tag + "] stash deleted only after persist", !Directory.Exists(folder));
        else Check("badge162[" + tag + "] stash KEPT while persist deferred (never delete referenced artwork)", Directory.Exists(folder) && File.Exists(badge) && File.Exists(stash));
    }
});

Test("Unstub retry re-runs the Seerr side and never claims false success", () =>
{
    var data = Path.Combine(tmpRoot, "s162-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "await.mkv"); // no file: placeholder already gone
    var id = Guid.NewGuid().ToString();
    var reg = new StubRegistry(data);
    PutEntry(reg, id, pth, "awaiting-restoration", "opS");
    var env = MakeEnv(item: null, data: data, reg: reg); // Seerr off by default -> no network, deterministic
    var (ok, msg) = env.Svc.UnstubItem(id);
    Check("seerr162 no false success when the Seerr side cannot run", !ok && (msg ?? "").Contains("Seerr re-request FAILED") && (msg ?? "").Contains("retry"), msg);
    Check("seerr162 state untouched by a failed retry", EntryState(reg, pth) == "awaiting-restoration");
    BigFile(pth); // the provider file lands
    var (ok2, msg2) = env.Svc.UnstubItem(id);
    Check("seerr162 real file at the path still wins the retry", ok2 && (msg2 ?? "").Contains("restored"), msg2);
});

Test("crash recovery shares the per-file lock (never fights an active op)", () =>
{
    var data = Path.Combine(tmpRoot, "l162-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "live.mkv"), 200000); // original still in place (crash before the swap)
    var id = Guid.NewGuid().ToString();
    var reg = new StubRegistry(data);
    PutEntry(reg, id, pth, "stubbing", "opL");
    StubJournal.Upsert(data, new JournalEntry { OpId = "opL", Phase = JournalPhase.Preparing, Action = "stub", ItemId = id, Path = pth, TempPath = pth + ".aod-opL.tmp", CreatedAt = DateTime.UtcNow.ToString("o") });
    var lk = StubRegistry.PathLock(pth);
    System.Threading.Monitor.Enter(lk);
    try
    {
        var t = new System.Threading.Thread(() => { _ = MakeEnv(item: null, data: data, reg: reg).Svc; }); // constructor Reconcile must DEFER
        t.Start();
        Check("reconcile162 recovery thread finished while the lock was held", t.Join(15000));
        Check("reconcile162 entry untouched while the file is busy", EntryState(reg, pth) == "stubbing", EntryState(reg, pth) ?? "null");
        Check("reconcile162 journal kept while the file is busy", StubJournal.Load(data).Count == 1);
    }
    finally { System.Threading.Monitor.Exit(lk); }
    _ = MakeEnv(item: null, data: data, reg: reg).Svc; // lock free: recovery proceeds
    Check("reconcile162 interrupted archive recovered once free", EntryState(reg, pth) == null, EntryState(reg, pth) ?? "null");
    Check("reconcile162 journal cleared once free", StubJournal.Load(data).Count == 0);
});

// ================= filter, identity & badge regressions =================

(StubService Svc, bool NextCalled, int Status, object Result) RunFilterDelete(StubService svc, HttpContext http, string method = "DELETE")
{
    Helpers.PropSet(http.Request, "Method", method);
    var f = new StubOnDeleteFilter();
    var actionCtx = new Microsoft.AspNetCore.Mvc.ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(), new TestActionDescriptor());
    var filters = new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>();
    var exec = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(actionCtx, filters, new Dictionary<string, object>(), new TestActionDescriptor());
    var nextCalled = false;
    f.OnActionExecutionAsync(exec, () =>
    {
        nextCalled = true;
        return System.Threading.Tasks.Task.FromResult<Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext>(
            new Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext(exec, filters, null));
    }).GetAwaiter().GetResult();
    var st = exec.Result is Microsoft.AspNetCore.Mvc.StatusCodeResult sc ? (int)sc.StatusCode
        : exec.Result is Microsoft.AspNetCore.Mvc.ObjectResult orc ? (orc.StatusCode ?? 200)
        : exec.Result == null ? 0 : -1;
    return (svc, nextCalled, st, exec.Result);
}

Test("filter163 every native delete route variation is intercepted (trailing slash, case, bulk) - disposable media", () =>
{
    var data = Path.Combine(tmpRoot, "f163-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    (int status, bool nextCalled, bool stubbed, string pth) Case(string urlPath, string queryIds = null, string fileName = "x.mkv", string method = "DELETE", Action<PluginConfiguration> extra = null)
    {
        var d = Path.Combine(data, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d);
        var pth = BigFile(Path.Combine(d, fileName), 400000);
        var mv = MovieFile(pth, "Case");
        var e2 = MakeEnv(item: mv, data: d, cfg: c => { c.StubOnDelete = true; extra?.Invoke(c); }, persistResult: true);
        var http = MakeHttpContext(e2.Svc, urlPath.Replace("{id}", mv.Id.ToString()), method, queryIds, userId: e2.User.Id);
        var r = RunFilterDelete(e2.Svc, http, method);
        return (r.Status, r.NextCalled, StubFormat.Inspect(pth).IsConfirmedStub, pth);
    }
    var c1 = Case("/Items/{id}");
    Check("filter163 plain route intercepted (204, stubbed, no fall-through)", c1.status == 204 && c1.stubbed && !c1.nextCalled, "st=" + c1.status);
    var c2 = Case("/Items/{id}/");
    Check("filter163 TRAILING SLASH intercepted (live-verified native route variation)", c2.status == 204 && c2.stubbed && !c2.nextCalled, "st=" + c2.status);
    var c3 = Case("/items/{id}/");
    Check("filter163 lowercase + slash intercepted", c3.status == 204 && c3.stubbed && !c3.nextCalled, "st=" + c3.status);
    var id4 = Guid.NewGuid().ToString();
    var d4 = Path.Combine(data, "bulk"); Directory.CreateDirectory(d4);
    var p4 = BigFile(Path.Combine(d4, "b.mkv"), 400000);
    var m4 = MovieFile(p4, "Bulk");
    var e4 = MakeEnv(item: m4, data: d4, cfg: c => c.StubOnDelete = true, persistResult: true);
    var h4 = MakeHttpContext(e4.Svc, "/Items/", "DELETE", m4.Id.ToString(), userId: e4.User.Id);
    var r4 = RunFilterDelete(e4.Svc, h4);
    Check("filter163 bulk DELETE /Items/?ids= intercepted", r4.Status == 204 && !r4.NextCalled && StubFormat.Inspect(p4).IsConfirmedStub, "st=" + r4.Status);
    var c5 = Case("/Items/{id}", fileName: "get.mkv", method: "GET");
    Check("filter163 non-DELETE passes through untouched", c5.nextCalled && c5.status == 0 && !c5.stubbed);
});

Test("fs163 File.Exists==false never greenlights native deletion; uncertainty fails closed", () =>
{
    var data = Path.Combine(tmpRoot, "fs163-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "real.mkv"), 400000);
    Check("fs163 real probe: file -> Exists", ArchiveFileProbe.ProbeReal(pth) == ArchiveFileState.Exists);
    Check("fs163 real probe: absent file -> VerifiedMissing", ArchiveFileProbe.ProbeReal(Path.Combine(data, "nope.mkv")) == ArchiveFileState.VerifiedMissing);
    // A7: a DIRECTORY at a media path is Uncertain, never VerifiedMissing - the native
    // delete resolves delete paths that can include containing directories, so "the path
    // is a folder" must never green-light the native fall-through.
    Check("fs163 real probe: directory -> Uncertain (never a green light)", ArchiveFileProbe.ProbeReal(data) == ArchiveFileState.Uncertain);
    var unc = Path.Combine(data, "unc.mkv");
    var mv = MovieFile(BigFile(unc, 400000), "Unc");
    var env = MakeEnv(item: mv, data: data);
    ArchiveFileProbe.TestSeam = p => p.Contains("unc.mkv") ? ArchiveFileState.Uncertain : ArchiveFileProbe.ProbeReal(p);
    try
    {
        var http = MakeHttpContext(env.Svc, "/Items/", "DELETE", mv.Id.ToString(), userId: env.User.Id);
        var v = Evaluate(env.Svc, http, mv.Id.ToString());
        Check("fs163 uncertain storage -> delete REFUSED (Indeterminate)", v.Kind == "Indeterminate" && (v.Message ?? "").Contains("uncertain"), v.Kind + " " + v.Message);
        Check("fs163 uncertain blocks the whole bulk", BulkBlocked(env.Svc, http).Contains(mv.Id.ToString()));
    }
    finally { ArchiveFileProbe.TestSeam = null; }
    Check("fs163 uncertain never touched the file", File.Exists(unc) && !StubFormat.Inspect(unc).IsConfirmedStub);
    var mv2 = MovieFile(Path.Combine(data, "gone-dir", "x.mkv"), "Gone"); // parent absent: confirmed absence
    var env2 = MakeEnv(item: mv2, data: data);
    var http2 = MakeHttpContext(env2.Svc, "/Items/" + mv2.Id, "DELETE", userId: env2.User.Id);
    var v2 = Evaluate(env2.Svc, http2, mv2.Id.ToString());
    Check("fs163 confirmed absence still falls through (record-only delete)", v2.Kind == "NotApplicable", v2.Kind);
    Check("fs163 absence does not block the bulk", !BulkBlocked(env2.Svc, http2).Contains(mv2.Id.ToString()));
});

Test("reconcile163 recovery acts on FRESH state, never a stale snapshot (reload under the lock)", () =>
{
    var data = Path.Combine(tmpRoot, "rc163-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "live.mkv"); // original in place (crash before the swap)
    var id = Guid.NewGuid().ToString();
    var reg = new StubRegistry(data);
    PutEntry(reg, id, pth, "stubbing", "opR");
    StubJournal.Upsert(data, new JournalEntry { OpId = "opR", Phase = JournalPhase.Preparing, Action = "stub", ItemId = id, Path = pth, TempPath = pth + ".aod-opR.tmp", CreatedAt = DateTime.UtcNow.ToString("o") });
    var lk = StubRegistry.PathLock(pth);
    System.Threading.Monitor.Enter(lk);
    try
    {
        var t = new System.Threading.Thread(() => { _ = MakeEnv(item: null, data: data, reg: reg).Svc; }); // must DEFER (busy)
        t.Start();
        // while recovery waits, the concurrent op COMPLETES: swap done, state stubbed, journal resolved
        WriteStub(pth, "opR");
        reg.Mutate(id, x => x.State = "stubbed");
        reg.Save();
        StubJournal.Remove(data, "opR");
        Check("reconcile163 recovery thread finished while the lock was held", t.Join(15000));
    }
    finally { System.Threading.Monitor.Exit(lk); }
    _ = MakeEnv(item: null, data: data, reg: reg).Svc; // lock free: recovery runs on the reloaded state
    Check("reconcile163 healthy stubbed entry SURVIVES the stale 'stubbing' window", EntryState(reg, pth) == "stubbed", EntryState(reg, pth) ?? "null");
    Check("reconcile163 stub file intact", StubFormat.Inspect(pth).IsConfirmedStub);
    Check("reconcile163 journal stays clean", StubJournal.Load(data).Count == 0);
});

Test("playback163 restoration commits defer under the per-file lock (no unlocked mutate race)", () =>
{
    var data = Path.Combine(tmpRoot, "pb163-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "m.mkv");
    WriteStub(pth, "opP"); // stub at construction: the ctor Reconcile keeps the entry stubbed
    var id = Guid.NewGuid().ToString();
    var item = new FakeMovie { Id = Guid.Parse(id), Name = "M [Archived]", Path = pth, Overview = StubService.OverviewNotice + " history" };
    var reg = new StubRegistry(data);
    PutEntry(reg, id, pth, "stubbed", "opP");
    var env = MakeEnv(item: item, data: data, reg: reg, cfg: c => c.RestoreOnPlayback = true);
    BigFile(pth); // a real file lands back at the path AFTER reconciliation ran
    var lk = StubRegistry.PathLock(pth);
    System.Threading.Monitor.Enter(lk);
    try
    {
        // the busy attempt must come from ANOTHER thread - Monitor locks are reentrant
        (bool ok, string msg) res = (true, null);
        var t = new System.Threading.Thread(() => res = env.Svc.RequestRestorationOnPlayback(item, env.User.Id));
        t.Start();
        Check("playback163 busy attempt finished while the lock was held", t.Join(15000));
        Check("playback163 busy path DEFERS instead of mutating unlocked", !res.ok && (res.msg ?? "").Contains("deferred"), res.msg);
        Check("playback163 state untouched while busy", EntryState(reg, pth) == "stubbed", EntryState(reg, pth) ?? "null");
        Check("playback163 markers untouched while busy", item.Name.EndsWith(" [Archived]", StringComparison.Ordinal));
    }
    finally { System.Threading.Monitor.Exit(lk); }
    var (ok2, msg2) = env.Svc.RequestRestorationOnPlayback(item, env.User.Id);
    Check("playback163 proceeds once the path is free", ok2 && (msg2 ?? "").Contains("already at the path"), msg2);
    Check("playback163 restored + markers cleared", EntryState(reg, pth) == "restored" && item.Name == "M" && !item.Overview.StartsWith(StubService.OverviewNotice, StringComparison.Ordinal));
    // Unstub retry branch: same defer-while-busy contract (no new MakeEnv - no Reconcile between)
    var pth2 = Path.Combine(data, "m2.mkv");
    var id2 = Guid.NewGuid().ToString();
    PutEntry(reg, id2, pth2, "awaiting-restoration", "opP2");
    BigFile(pth2);
    var lk2 = StubRegistry.PathLock(pth2);
    System.Threading.Monitor.Enter(lk2);
    try
    {
        (bool ok, string msg) res = (true, null);
        var t = new System.Threading.Thread(() => res = env.Svc.UnstubItem(id2));
        t.Start();
        Check("playback163 busy unstub attempt finished while the lock was held", t.Join(15000));
        Check("playback163 unstub retry DEFERS while the path is busy", !res.ok && (res.msg ?? "").Contains("being worked on"), res.msg);
        Check("playback163 retry state untouched while busy", EntryState(reg, pth2) == "awaiting-restoration");
    }
    finally { System.Threading.Monitor.Exit(lk2); }
    var (ok4, msg4) = env.Svc.UnstubItem(id2);
    Check("playback163 retry restored once free", ok4 && (msg4 ?? "").Contains("restored"), msg4);
});

Test("identity163a stale Radarr id is never trusted - the Seerr retry picks the VERIFIED provider", () =>
{
    var data = Path.Combine(tmpRoot, "id163-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "await.mkv"); // no file: placeholder already gone (retry pass)
    var id = Guid.NewGuid().ToString();
    var reg = new StubRegistry(data);
    reg.Put(new StubEntry { ItemId = id, Title = "M", Path = pth, State = "awaiting-restoration", OpId = "opI", Kind = "movie", RadarrMovieId = 99, StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var movie = new FakeMovie { Id = Guid.Parse(id), Name = "M", Path = pth };
    movie.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "293863" };
    var env = MakeEnv(item: movie, data: data, reg: reg, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.SeerrEnabled = true; c.SeerrUrl = "http://seerr.test"; c.SeerrApiKey = "sk"; });
    var calls = new List<string>();
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q.StartsWith("/api/v3/movie/99")) return ArrOk("{\"id\":99,\"path\":\"C:/elsewhere\",\"movieFile\":{\"path\":\"C:/elsewhere/other.mkv\"}}");
        if (m == "GET" && q == "/api/v3/movie") return ArrOk("[]");
        if (m == "PUT") return ArrOk("{\"id\":99}");
        return ArrOk("[]");
    };
    var seerrCalls = new List<string>();
    env.Svc.SeerrClientFactory = (u, k) =>
    {
        var c = new SeerrClient(u, k);
        c.Sender = req =>
        {
            seerrCalls.Add(req.Method + " " + req.RequestUri.PathAndQuery);
            if (req.Method == System.Net.Http.HttpMethod.Get) return ArrOk("{\"title\":\"M\",\"mediaInfo\":{\"status\":4,\"requests\":[]}}");
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Created);
        };
        return c;
    };
    var (ok, msg) = env.Svc.UnstubItem(id);
    Check("identity163a stale Radarr movie never re-marked (no PUT)", !calls.Any(c => c.StartsWith("PUT")), string.Join(" | ", calls));
    Check("identity163a Seerr re-request ran instead of the stale match", seerrCalls.Any(c => c.StartsWith("POST /api/v1/request")), string.Join(" | ", seerrCalls));
    Check("identity163a honest success via Seerr", ok && (msg ?? "").Contains("Seerr"), msg);
    // same stale match, Seerr DISABLED/unreachable: honest failure, never the stale-id success
    env.Svc.SeerrClientFactory = null;
    var (ok3, msg3) = env.Svc.UnstubItem(id);
    Check("identity163a no-provider retry stays honest (Seerr off)", !ok3 && (msg3 ?? "").Contains("FAILED"), msg3);
    Check("identity163a state untouched by failed retries", EntryState(reg, pth) == "awaiting-restoration");
});

Test("identity163b Sonarr verifies the EXACT episode; stale matches refuse everywhere (unstub/reacquire/play)", () =>
{
    var data = Path.Combine(tmpRoot, "id163b-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var spath = Path.Combine(showDir, "S01E02.mkv");
    var folder = showDir.Replace('\\', '/');
    // episode 11 verifies as the right SERIES + numbers, but its FILE moved under the id
    var epJson = "{\"id\":11,\"monitored\":false,\"seasonNumber\":1,\"episodeNumber\":2,\"series\":{\"id\":7,\"path\":\"" + folder + "\"},\"episodeFileId\":21}";
    var calls = new List<string>();
    Func<System.Net.Http.HttpRequestMessage, System.Net.Http.HttpResponseMessage> handler = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q.StartsWith("/api/v3/episode/11")) return ArrOk(epJson);
        if (m == "GET" && q.StartsWith("/api/v3/episodefile/21")) return ArrOk("{\"id\":21,\"path\":\"C:/other/S01E02.mkv\"}"); // NOT the recorded file
        if (m == "GET" && q == "/api/v3/series") return ArrOk("[{\"id\":7,\"path\":\"" + folder + "\"}]");
        if (m == "GET" && q.StartsWith("/api/v3/episode?")) return ArrOk("[{\"id\":11,\"seasonNumber\":1,\"episodeNumber\":2,\"episodeFileId\":21}]");
        if (m == "PUT") return ArrOk("{\"id\":11}");
        return ArrOk("[]");
    };
    // (c) unstub retry: episode file moved -> no re-mark, honest failure
    var idc = Guid.NewGuid().ToString();
    var reg = new StubRegistry(data);
    reg.Put(new StubEntry { ItemId = idc, Title = "E", Path = spath, State = "awaiting-restoration", OpId = "opC", Kind = "episode", SonarrSeriesId = 7, SonarrEpisodeIds = "11", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var epItem = new FakeEpisode { Id = Guid.Parse(idc), Name = "E [Archived]", Path = spath, ParentIndexNumber = 1, IndexNumber = 2 };
    var env = MakeEnv(item: epItem, data: data, reg: reg, cfg: c => { c.StubEpisodes = true; c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; });
    env.Svc.Sender = handler;
    var (okc, msgc) = env.Svc.UnstubItem(idc);
    Check("identity163c moved episode file -> never re-marked", !okc && !calls.Any(c => c.StartsWith("PUT")), msgc);
    Check("identity163c honest failure, state untouched (episode retries report the unavailable Seerr side, like movies)", (msgc ?? "").Contains("Seerr re-request FAILED") && EntryState(reg, spath) == "awaiting-restoration", msgc);
    // (d) Reacquire with a stale MOVIE match: NOT accepted, state preserved, no writes
    calls.Clear();
    var idd = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = idd, Title = "M", Path = Path.Combine(data, "m.mkv"), State = "deleted", OpId = "opD", Kind = "movie", RadarrMovieId = 99, StubbedAt = DateTime.UtcNow.AddHours(-2).ToString("o"), DeletedAt = DateTime.UtcNow.AddHours(-1).ToString("o") });
    reg.Save();
    var envR = MakeEnv(item: null, data: data, reg: reg, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    envR.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q.StartsWith("/api/v3/movie/99")) return ArrOk("{\"id\":99,\"path\":\"C:/elsewhere\",\"movieFile\":{\"path\":\"C:/elsewhere/other.mkv\"}}");
        if (m == "GET" && q == "/api/v3/movie") return ArrOk("[]");
        if (m == "PUT") return ArrOk("{\"id\":99}");
        return ArrOk("[]");
    };
    var (okd, msgd) = envR.Svc.Reacquire(idd);
    Check("identity163d reacquire stale movie -> NOT accepted", !okd && (msgd ?? "").Contains("NOT accepted"), msgd);
    Check("identity163d state preserved, no writes", reg.FindByItem(idd).State == "deleted" && !calls.Any(c => c.StartsWith("PUT") || c.StartsWith("POST")));
    // (e) play-to-restore on the stale episode: stub stays, nothing pressed
    calls.Clear();
    var ide = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = ide, Title = "E2", Path = spath, State = "stubbed", OpId = "opE", Kind = "episode", SonarrSeriesId = 7, SonarrEpisodeIds = "11", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    WriteStub(spath, "opE");
    var env2 = MakeEnv(item: epItem, data: data, reg: reg, cfg: c => { c.StubEpisodes = true; c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; c.RestoreOnPlayback = true; });
    env2.Svc.Sender = handler;
    var (oke, msge) = env2.Svc.RequestRestorationOnPlayback(epItem, env2.User.Id);
    Check("identity163e play on stale episode -> refused, stub intact", !oke && File.Exists(spath) && EntryState(reg, spath) == "stubbed" && !calls.Any(c => c.StartsWith("PUT")), msge);
});

Test("badge163 partial artwork is never deleted; deferred cleanup retries until it sticks", () =>
{
    var data = Path.Combine(tmpRoot, "bg163-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var art = Path.Combine(data, "art.png");
    using (var b = new SkiaSharp.SKBitmap(200, 120))
    {
        b.Erase(SkiaSharp.SKColors.Blue);
        using var img = SkiaSharp.SKImage.FromBitmap(b);
        using var d = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(art, d.ToArray());
    }
    var origBytes = File.ReadAllBytes(art);
    // TWO ImageInfos on the SAME provider file: a partial restore (one repointed, one left)
    // is exactly how still-referenced artwork used to die with the folder.
    var movie = MovieFile(BigFile(Path.Combine(data, "f.mkv"), 400000), "Dup");
    movie.ImageInfos = new[]
    {
        new MediaBrowser.Controller.Entities.ItemImageInfo { Path = art, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow },
        new MediaBrowser.Controller.Entities.ItemImageInfo { Path = art, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow }
    };
    var env = MakeEnv(item: movie, data: data, persistResult: true);
    Check("badge163 archive ok", env.Svc.StubItemCore(movie).ok);
    var folder = StubBadge.ImagesFolder(data, movie.Id.ToString());
    var badge = StubBadge.BadgePathFor(data, movie.Id.ToString(), "Primary", false);
    Check("badge163 BOTH infos badged", movie.ImageInfos.All(x => string.Equals(x.Path, badge, StringComparison.Ordinal)));
    var (ok1, m1) = env.Svc.UnstubItem(movie.Id.ToString());
    Check("badge163 placeholder removed", ok1 && EntryState(env.Reg, movie.Path) == "awaiting-restoration", m1);
    BigFile(movie.Path);
    var (ok, msg) = env.Svc.UnstubItem(movie.Id.ToString());
    Check("badge163 retry restored", ok && (msg ?? "").Contains("restored"), msg);
    Check("badge163 EVERY referencing ImageInfo repointed (partial-restore bug)", movie.ImageInfos.All(x => string.Equals(x.Path, art, StringComparison.Ordinal) && File.Exists(art)));
    Check("badge163 stash bytes preserved", File.ReadAllBytes(art).SequenceEqual(origBytes));
    Check("badge163 folder deleted only after full repoint + persist", !Directory.Exists(folder));
    // deferred persist: flag set, stash kept, and the NEXT pass (reconcile) retries until it sticks
    var data2 = Path.Combine(tmpRoot, "bg163b-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data2);
    var art2 = Path.Combine(data2, "art.png");
    File.WriteAllBytes(art2, origBytes);
    var movie2 = MovieFile(BigFile(Path.Combine(data2, "f.mkv"), 400000), "Dup2");
    movie2.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = art2, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    var reg2 = new StubRegistry(data2);
    var env2 = MakeEnv(item: movie2, data: data2, reg: reg2, persistResult: false);
    Check("badge163b archive ok (persist deferred)", env2.Svc.StubItemCore(movie2).ok);
    env2.Svc.UnstubItem(movie2.Id.ToString());
    BigFile(movie2.Path);
    var (okr, msgr) = env2.Svc.UnstubItem(movie2.Id.ToString());
    Check("badge163b retry restored", okr && (msgr ?? "").Contains("restored"), msgr);
    Check("badge163b cleanup flagged PENDING (deferred persist)", reg2.FindByItem(movie2.Id.ToString()).MarkersPending);
    Check("badge163b stash KEPT while pending", Directory.Exists(StubBadge.ImagesFolder(data2, movie2.Id.ToString())));
    var env3 = MakeEnv(item: movie2, data: data2, reg: reg2, persistResult: true); // ctor Reconcile = the retry pass
    Check("badge163b retry pass cleared the pending flag", !reg2.FindByItem(movie2.Id.ToString()).MarkersPending);
    Check("badge163b retry pass deleted the folder once persisted", !Directory.Exists(StubBadge.ImagesFolder(data2, movie2.Id.ToString())));
});

Test("badge163c deferred-cleanup retry is re-entrancy guarded (ItemUpdated fires INLINE from the persist)", () =>
{
    var data = Path.Combine(tmpRoot, "bg163c-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var art = Path.Combine(data, "art.png");
    using (var b = new SkiaSharp.SKBitmap(200, 120))
    {
        b.Erase(SkiaSharp.SKColors.Blue);
        using var img = SkiaSharp.SKImage.FromBitmap(b);
        using var d = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(art, d.ToArray());
    }
    var movie = MovieFile(BigFile(Path.Combine(data, "f.mkv"), 400000), "Re");
    movie.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = art, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    var reg = new StubRegistry(data);
    EventHandler<ItemChangeEventArgs> captured = null;
    Func<MethodInfo, object[], object> libCap = (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { captured = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return new List<BaseItem> { movie };
        if (m.Name == "GetItemById") return a[0] is Guid g && g == movie.Id ? movie : null;
        return null;
    };
    var env = MakeEnv(item: movie, data: data, reg: reg, libOverride: libCap,
        svcFactory: (l, u2, us, rg, se, lg) => new EventFiringStubService(l, u2, us, rg, se, lg));
    Check("badge163c archive ok", env.Svc.StubItemCore(movie).ok);
    env.Svc.UnstubItem(movie.Id.ToString()); // placeholder removed -> awaiting
    BigFile(movie.Path); // real file back
    var (okr, msgr) = env.Svc.UnstubItem(movie.Id.ToString()); // retry strip: persist deferred -> flag set
    Check("badge163c retry restored (persist deferred)", okr && (msgr ?? "").Contains("restored"), msgr);
    Check("badge163c pending flag set", reg.FindByItem(movie.Id.ToString()).MarkersPending);
    // Jellyfin raises ItemUpdated INLINE from the persist: wire exactly that chain -
    // every persist re-raises the captured handler, so an unguarded retry recurses
    // without bound (stack overflow). Guarded, all of it stays shallow.
    var svc0 = (EventFiringStubService)env.Svc;
    svc0.OnPersist = it => captured?.Invoke(null, new ItemChangeEventArgs { Item = it }); // from now on every persist re-raises the handler, exactly like Jellyfin
    captured?.Invoke(null, new ItemChangeEventArgs { Item = movie }); // handler -> StripMarkers -> persist -> INLINE event -> handler -> guard must hold
    captured?.Invoke(null, new ItemChangeEventArgs { Item = movie });
    var svc = (EventFiringStubService)env.Svc;
    Check("badge163c guard held: persist count bounded (no recursion)", svc.PersistCount <= 8, "persists=" + svc.PersistCount);
    Check("badge163c still pending + stash kept (persist keeps deferring)", reg.FindByItem(movie.Id.ToString()).MarkersPending && Directory.Exists(StubBadge.ImagesFolder(data, movie.Id.ToString())));
});

Test("badge163d pending cleanup resolves when the item leaves the library (no forever-bookkeeping)", () =>
{
    var data = Path.Combine(tmpRoot, "bg163d-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var art = Path.Combine(data, "art.png");
    using (var b = new SkiaSharp.SKBitmap(200, 120))
    {
        b.Erase(SkiaSharp.SKColors.Blue);
        using var img = SkiaSharp.SKImage.FromBitmap(b);
        using var d = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(art, d.ToArray());
    }
    var movie = MovieFile(BigFile(Path.Combine(data, "f.mkv"), 400000), "V");
    movie.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = art, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    var reg = new StubRegistry(data);
    var env = MakeEnv(item: movie, data: data, reg: reg, persistResult: false);
    Check("badge163d archive ok", env.Svc.StubItemCore(movie).ok);
    env.Svc.UnstubItem(movie.Id.ToString());
    BigFile(movie.Path);
    var (okr, msgr) = env.Svc.UnstubItem(movie.Id.ToString());
    Check("badge163d restored, cleanup pending, stash kept", okr && reg.FindByItem(movie.Id.ToString()).MarkersPending && Directory.Exists(StubBadge.ImagesFolder(data, movie.Id.ToString())), msgr);
    // item gone from the library: the reconcile sweep must clear the flag and drop the
    // stash instead of bookkeeping forever
    var env2 = MakeEnv(item: null, data: data, reg: reg, persistResult: true);
    _ = env2.Svc;
    Check("badge163d vanished item: flag cleared", !reg.FindByItem(movie.Id.ToString()).MarkersPending);
    Check("badge163d vanished item: stash dropped", !Directory.Exists(StubBadge.ImagesFolder(data, movie.Id.ToString())));
});

// ================= probe, identity & badge regressions =================

Test("fs164 disconnected storage is never a confirmed absence (probe + native-delete protection)", () =>
{
    var data = Path.Combine(tmpRoot, "fs164-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    // (a) real probe: DirectoryNotFoundException alone proves NOTHING - an unmapped
    // drive / offline share answers it for every path beneath. Windows: an unreachable
    // UNC root. POSIX: a directory WITHOUT execute permission answers EACCES for every
    // path beneath - the same fail-closed shape.
    var deadDir = Path.Combine(data, "dead-164");
    Directory.CreateDirectory(deadDir);
    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(deadDir, UnixFileMode.UserRead);
    var unres = OperatingSystem.IsWindows() ? "\\\\aod-no-such-share-164\\folder\\f.mkv" : Path.Combine(deadDir, "f.mkv");
    var st = ArchiveFileProbe.ProbeReal(unres);
    Check("fs164 unresolvable root -> NOT VerifiedMissing", st != ArchiveFileState.VerifiedMissing, st.ToString());
    // controls: a reachable tree still answers confirmed absence (no over-refusal)
    Check("fs164 reachable tree, absent dir leaf -> VerifiedMissing", ArchiveFileProbe.ProbeReal(Path.Combine(data, "no-such-dir-164", "f.mkv")) == ArchiveFileState.VerifiedMissing);
    Check("fs164 reachable, absent file -> VerifiedMissing", ArchiveFileProbe.ProbeReal(Path.Combine(data, "nope-164.mkv")) == ArchiveFileState.VerifiedMissing);
    // (b) native-delete protection: a covered delete on the disconnected path is REFUSED
    // (never falls through to a native delete) and blocks the whole bulk
    var uncRoot = OperatingSystem.IsWindows() ? "\\\\aod-no-such-share-164\\share" : deadDir; // server + SHARE: a bare server root is not a directory
    var uncItem = MovieFile(Path.Combine(uncRoot, "f.mkv"), "Unc164");
    var env = MakeEnv(item: uncItem, data: data, libOverride: (m, a) =>
    {
        // the disconnected root must count as a covered library for the scope gate -
        // everything else behaves like the default fake
        if (m.Name == "GetVirtualFolders") return new List<MediaBrowser.Model.Entities.VirtualFolderInfo>
        { new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = Guid.Empty.ToString(), Name = "default", Locations = new[] { tmpRoot, data, uncRoot } } };
        if (m.Name == "GetItemList") return new List<BaseItem> { uncItem };
        if (m.Name == "GetItemById") return a[0] is Guid g && g == uncItem.Id ? uncItem : null;
        return null;
    });
    var http = MakeHttpContext(env.Svc, "/Items/", "DELETE", uncItem.Id.ToString(), userId: env.User.Id);
    var v = Evaluate(env.Svc, http, uncItem.Id.ToString());
    Check("fs164 disconnected path -> delete REFUSED (Indeterminate)", v.Kind == "Indeterminate" && (v.Message ?? "").Contains("uncertain"), v.Kind + " " + v.Message);
    Check("fs164 disconnected path blocks the whole bulk", BulkBlocked(env.Svc, http).Contains(uncItem.Id.ToString()));
    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(deadDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
});

Test("identity164 Sonarr without a file record stays restorable (stable identity); Radarr fallback never bypasses strict identity", () =>
{
    var data = Path.Combine(tmpRoot, "id164-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var spath = Path.Combine(showDir, "S01E02.mkv");
    var folder = showDir.Replace('\\', '/');
    var calls = new List<string>();
    // (a) Sonarr DROPPED the episode-file record: series + numbers still verify ->
    // restoration stays possible (stable identity, never the numeric id alone)
    var epJson = "{\"id\":11,\"monitored\":false,\"seasonNumber\":1,\"episodeNumber\":2,\"series\":{\"id\":7,\"path\":\"" + folder + "\"}}";
    var listJson = "[{\"id\":11,\"seasonNumber\":1,\"episodeNumber\":2}]";
    // (b) same shape but the provider's numbers disagree -> NOT this episode anywhere
    var epWrong = "{\"id\":11,\"monitored\":false,\"seasonNumber\":2,\"episodeNumber\":5,\"series\":{\"id\":7,\"path\":\"" + folder + "\"}}";
    var listWrong = "[{\"id\":12,\"seasonNumber\":1,\"episodeNumber\":3}]";
    bool wrong = false;
    Func<System.Net.Http.HttpRequestMessage, System.Net.Http.HttpResponseMessage> handler = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q.StartsWith("/api/v3/episode/11")) return ArrOk(wrong ? epWrong : epJson);
        if (m == "GET" && q == "/api/v3/series") return ArrOk("[{\"id\":7,\"path\":\"" + folder + "\"}]");
        if (m == "GET" && q.StartsWith("/api/v3/episode?")) return ArrOk(wrong ? listWrong : listJson);
        if (m == "PUT") return ArrOk("{\"id\":11}");
        return ArrOk("[]");
    };
    var reg = new StubRegistry(data);
    var ida = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = ida, Title = "E", Path = spath, State = "awaiting-restoration", OpId = "opA", Kind = "episode", SonarrSeriesId = 7, SonarrEpisodeIds = "11", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var epItem = new FakeEpisode { Id = Guid.Parse(ida), Name = "E [Archived]", Path = spath, ParentIndexNumber = 1, IndexNumber = 2 };
    var env = MakeEnv(item: epItem, data: data, reg: reg, cfg: c => { c.StubEpisodes = true; c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; });
    env.Svc.Sender = handler;
    var (oka, msgr) = env.Svc.UnstubItem(ida);
    Check("identity164a Sonarr dropped the file record -> re-request STILL RUNS (series+episode identity)", oka && calls.Any(c => c.StartsWith("PUT")), msgr);
    Check("identity164a state stays awaiting (file not back yet)", reg.FindByItem(ida).State == "awaiting-restoration", reg.FindByItem(ida).State);
    // (b) numbers disagree under the stored id AND no matching episode anywhere -> refuse
    calls.Clear(); wrong = true;
    var idb = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = idb, Title = "E2", Path = spath, State = "awaiting-restoration", OpId = "opB", Kind = "episode", SonarrSeriesId = 7, SonarrEpisodeIds = "11", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var epItem2 = new FakeEpisode { Id = Guid.Parse(idb), Name = "E2 [Archived]", Path = spath, ParentIndexNumber = 1, IndexNumber = 2 };
    var env2 = MakeEnv(item: epItem2, data: data, reg: reg, cfg: c => { c.StubEpisodes = true; c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; });
    env2.Svc.Sender = handler;
    var (okb, msgb) = env2.Svc.UnstubItem(idb);
    Check("identity164b numbers disagree -> refused, no writes, state untouched", !okb && !calls.Any(c => c.StartsWith("PUT")) && reg.FindByItem(idb).State == "awaiting-restoration", msgb);
    // (c) Radarr fallback must NEVER bypass a failed strict identity: stored id stale
    // AND the folder fallback finds a movie whose OWN file sits elsewhere in that
    // folder (competing) -> ambiguity -> refuse, no action on the wrong movie
    calls.Clear(); wrong = false;
    var movDir = Path.Combine(data, "Movies"); Directory.CreateDirectory(movDir);
    var mp = Path.Combine(movDir, "m.mkv");
    var mfolder = movDir.Replace('\\', '/');
    var idc2 = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = idc2, Title = "M", Path = mp, State = "awaiting-restoration", OpId = "opC", Kind = "movie", RadarrMovieId = 39, StubbedAt = DateTime.UtcNow.AddHours(-2).ToString("o") });
    reg.Save();
    var envR = MakeEnv(item: null, data: data, reg: reg, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    envR.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q.StartsWith("/api/v3/movie/39")) return ArrOk("{\"id\":39,\"path\":\"C:/elsewhere\",\"movieFile\":{\"path\":\"C:/elsewhere/other.mkv\"}}");
        if (m == "GET" && q.StartsWith("/api/v3/movie/40")) return ArrOk("{\"id\":40,\"path\":\"" + mfolder + "\",\"movieFile\":{\"path\":\"" + mfolder + "/other.mkv\"}}");
        if (m == "GET" && q == "/api/v3/movie") return ArrOk("[{\"id\":40,\"path\":\"" + mfolder + "\",\"movieFile\":{\"path\":\"" + mfolder + "/other.mkv\"}}]");
        if (m == "PUT") return ArrOk("{\"id\":40}");
        return ArrOk("[]");
    };
    var (okc, msgc) = envR.Svc.UnstubItem(idc2);
    Check("identity164c competing folder file -> fallback refuses (no bypass)", !okc && !calls.Any(c => c.StartsWith("PUT") || c.StartsWith("POST")), msgc);
    Check("identity164c state + stored id untouched", reg.FindByItem(idc2).State == "awaiting-restoration" && reg.FindByItem(idc2).RadarrMovieId == 39);
    // (d) control: the folder movie WITHOUT its own file is the legit fallback match
    calls.Clear();
    var idd2 = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = idd2, Title = "M2", Path = mp, State = "awaiting-restoration", OpId = "opD", Kind = "movie", RadarrMovieId = 39, StubbedAt = DateTime.UtcNow.AddHours(-2).ToString("o") });
    reg.Save();
    envR.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        calls.Add(m + " " + q);
        if (m == "GET" && q.StartsWith("/api/v3/movie/39")) return ArrOk("{\"id\":39,\"path\":\"C:/elsewhere\",\"movieFile\":{\"path\":\"C:/elsewhere/other.mkv\"}}");
        if (m == "GET" && q.StartsWith("/api/v3/movie/41")) return ArrOk("{\"id\":41,\"path\":\"" + mfolder + "\"}");
        if (m == "GET" && q == "/api/v3/movie") return ArrOk("[{\"id\":41,\"path\":\"" + mfolder + "\"}]");
        if (m == "PUT") return ArrOk("{\"id\":41}");
        return ArrOk("[]");
    };
    var (okd, msgd) = envR.Svc.UnstubItem(idd2);
    Check("identity164d file-less folder movie -> fallback resolves + re-marks", okd && calls.Any(c => c.StartsWith("PUT /api/v3/movie/41")), msgd);
});

Test("badge164 pending survives a FAILED folder cleanup until it actually completes", () =>
{
    var data = Path.Combine(tmpRoot, "bg164-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var art = Path.Combine(data, "art.png");
    using (var b = new SkiaSharp.SKBitmap(200, 120))
    {
        b.Erase(SkiaSharp.SKColors.Blue);
        using var img = SkiaSharp.SKImage.FromBitmap(b);
        using var d = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(art, d.ToArray());
    }
    var movie = MovieFile(BigFile(Path.Combine(data, "f.mkv"), 400000), "Lock");
    movie.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = art, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    var reg = new StubRegistry(data);
    var env = MakeEnv(item: movie, data: data, reg: reg, persistResult: true);
    Check("badge164 archive ok", env.Svc.StubItemCore(movie).ok);
    var folder = StubBadge.ImagesFolder(data, movie.Id.ToString());
    env.Svc.UnstubItem(movie.Id.ToString()); // placeholder removed
    BigFile(movie.Path);
    // lock one stash file: the persist SUCCEEDS but the folder delete cannot complete
    var locked = Directory.GetFiles(folder).First();
    var win164 = OperatingSystem.IsWindows();
    // Windows: the read-only attribute blocks the delete. POSIX: strip WRITE from the
    // stash folder (unlink inside a non-writable dir fails) - same incomplete cleanup.
    if (win164) File.SetAttributes(locked, FileAttributes.ReadOnly);
    else File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    var (okr, msgr) = env.Svc.UnstubItem(movie.Id.ToString());
    Check("badge164 persist ok but cleanup FAILED -> flag KEPT", okr && reg.FindByItem(movie.Id.ToString()).MarkersPending, msgr);
    Check("badge164 stash kept while cleanup incomplete", Directory.Exists(folder));
    if (win164) File.SetAttributes(locked, FileAttributes.Normal);
    else File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    var env2 = MakeEnv(item: movie, data: data, reg: reg, persistResult: true); // ctor Reconcile = retry pass
    var after = reg.FindByItem(movie.Id.ToString());
    Check("badge164 cleanup completed -> flag cleared", after != null && !after.MarkersPending);
    Check("badge164 stash gone once cleanup completed", !Directory.Exists(folder));
});

// ================= delete semantics (second-delete purge) + watched default =================
// Disposable-media smoke coverage: every block below writes REAL files under tmpRoot
// (BigFile/WriteStub), swaps them through the real archive/purge code and checks the disk.

Test("PD165a one batch request never archives AND purges the same file (duplicate ids deduped)", () =>
{
    var data = Path.Combine(tmpRoot, "pd165a-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "x.mkv"), 400000);
    var item = MovieFile(pth);
    var e2 = MakeEnv(item: item, data: data);
    var id = item.Id.ToString();
    var h = MakeHttpContext(e2.Svc, "/Items", "DELETE", queryIds: id + "," + id, userId: e2.User.Id);
    Check("PD165a both occurrences blocked into the batch", BulkBlocked(e2.Svc, h).Count == 2);
    var v1 = Evaluate(e2.Svc, h, id);
    Check("PD165a first occurrence -> Stub", v1.Kind == "Stub", v1.Kind);
    var (ok1, m1) = e2.Svc.StubItemCoreForUser(item, Initiator.FromUser(e2.User.Id.ToString()));
    Check("PD165a archived", ok1, m1);
    var v2 = Evaluate(e2.Svc, h, id);
    Check("PD165a second occurrence sees the fresh stub", v2.Kind == "Purge", v2.Kind);
    Check("PD165a same path -> regular-selection batch KEEPS it (never archive+purge one file in one request)", v2.Path == v1.Path);
    Check("PD165a file still the stub, entry still stubbed", StubFormat.Inspect(pth).IsConfirmedStub && EntryState(e2.Reg, pth) == "stubbed");
});

Test("PD165b bulk selection with a verified stub purges it (tombstoned, honest)", () =>
{
    var data = Path.Combine(tmpRoot, "pd165b-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "y.mkv");
    WriteStub(pth, "opB");
    var item = MovieFile(pth);
    var e2 = MakeEnv(item: item, data: data);
    var id = item.Id.ToString();
    PutEntry(e2.Reg, id, pth, "stubbed", "opB", DateTime.UtcNow.AddHours(-3));
    var h = MakeHttpContext(e2.Svc, "/Items", "DELETE", queryIds: id, userId: e2.User.Id);
    Check("PD165b verified stub blocks the bulk (never native)", BulkBlocked(e2.Svc, h).Count == 1);
    var v = Evaluate(e2.Svc, h, id);
    Check("PD165b -> Purge verdict", v.Kind == "Purge", v.Kind);
    var (ok, msg) = e2.Svc.PurgeItemForUser(id, Initiator.FromUser(e2.User.Id.ToString()));
    Check("PD165b purged + tombstoned", ok && !File.Exists(pth) && EntryState(e2.Reg, pth) == "deleted", msg);
});

Test("PD165c restored REAL media is never purged (archive path + service refusal)", () =>
{
    var data = Path.Combine(tmpRoot, "pd165c-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "z.mkv");
    WriteStub(pth, "opC");
    var item = MovieFile(pth);
    var e2 = MakeEnv(item: item, data: data);
    PutEntry(e2.Reg, item.Id.ToString(), pth, "stubbed", "opC");
    File.WriteAllBytes(pth, new byte[400000]); // restored: real media at the recorded path
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("PD165c real media -> archive path, NEVER purge", v.Kind == "Stub", v.Kind);
    Check("PD165c real file intact", new FileInfo(pth).Length == 400000);
    var (ok, msg) = e2.Svc.PurgeItem(item.Id.ToString());
    Check("PD165c service purge also refuses (not a confirmed stub)", !ok && msg.Contains("not a confirmed placeholder"), msg);
});

Test("PD165d op-id mismatch (placeholder swapped/foreign) refuses, file kept", () =>
{
    var data = Path.Combine(tmpRoot, "pd165d-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "w.mkv");
    WriteStub(pth, "opD-file");
    var item = MovieFile(pth);
    var e2 = MakeEnv(item: item, data: data);
    PutEntry(e2.Reg, item.Id.ToString(), pth, "stubbed", "opD-registry");
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("PD165d mismatch -> Refused, never purged", v.Kind == "Refused", v.Kind);
    Check("PD165d file kept", File.Exists(pth));
});

Test("PD165e orphan placeholder (no registry record) refuses - nothing to tombstone", () =>
{
    var data = Path.Combine(tmpRoot, "pd165e-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "v.mkv");
    WriteStub(pth, "opE"); // no PutEntry: the registry does not vouch for it
    var item = MovieFile(pth);
    var e2 = MakeEnv(item: item, data: data);
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("PD165e orphan -> Refused", v.Kind == "Refused", v.Kind);
    var (ok, _) = e2.Svc.PurgeItem(item.Id.ToString());
    Check("PD165e purge without a record refuses", !ok);
});

Test("PD165f legacy placeholder (no op-id in header) stays purgable", () =>
{
    var data = Path.Combine(tmpRoot, "pd165f-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "u.mkv");
    File.WriteAllBytes(pth, System.Text.Encoding.UTF8.GetBytes(StubFormat.LegacyMagic + "\nlegacy body"));
    var item = MovieFile(pth);
    var e2 = MakeEnv(item: item, data: data);
    PutEntry(e2.Reg, item.Id.ToString(), pth, "stubbed", "opF"); // registry op-id, legacy header has none
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("PD165f legacy -> Purge (nothing to mismatch)", v.Kind == "Purge", v.Kind);
    var (ok, _) = e2.Svc.PurgeItem(item.Id.ToString());
    Check("PD165f legacy purge ok", ok && !File.Exists(pth));
});

Test("WD165a default gate OFF: unwatched single delete archives (watched or not)", () =>
{
    var data = Path.Combine(tmpRoot, "wd165a-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "m.mkv"), 400000);
    var item = MovieFile(pth);
    var e2 = MakeEnv(watched: false, item: item, data: data); // default cfg: RequireWatched off
    var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
    var v = Evaluate(e2.Svc, http, item.Id.ToString());
    Check("WD165a unwatched -> Stub verdict", v.Kind == "Stub", v.Kind);
    var (ok, _) = e2.Svc.StubItemCoreForUser(item, Initiator.FromUser(e2.User.Id.ToString()));
    Check("WD165a unwatched archived", ok && StubFormat.Inspect(pth).IsConfirmedStub);
});

Test("WD165b season batch archives UNWATCHED episodes by default", () =>
{
    var data = Path.Combine(tmpRoot, "wd165b-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2 };
    var env = MakeEnv(watched: false, item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (a, al, pu, sk, fl, pp) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()));
    Check("WD165b season: 2 unwatched archived, none skipped", a == 2 && al == 0 && sk.Count == 0 && fl.Count == 0 && pp.Count == 0,
        "a=" + a + " al=" + al + " sk=" + string.Join("|", sk) + " fl=" + string.Join("|", fl));
});

Test("WD165c series batch archives UNWATCHED episodes by default", () =>
{
    var data = Path.Combine(tmpRoot, "wd165c-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show2"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show"; series.Path = showDir;
    var ep = new FakeEpisode(); ep.Id = Guid.NewGuid(); ep.Name = "S01E01";
    ep.Path = BigFile(Path.Combine(showDir, "Show", "S01E01.mkv"), 400000);
    var children = new List<BaseItem> { ep };
    var env = MakeEnv(watched: false, item: series, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (a, al, pu, sk, fl, pp) = env.Svc.ArchiveContainer(series, Initiator.FromUser(env.User.Id.ToString()));
    Check("WD165c series: 1 unwatched archived, none skipped", a == 1 && al == 0 && sk.Count == 0 && fl.Count == 0 && pp.Count == 0,
        "a=" + a + " al=" + al + " sk=" + string.Join("|", sk) + " fl=" + string.Join("|", fl));
});

Test("WD165d default gate OFF: unwatched in a bulk selection is archived", () =>
{
    var data = Path.Combine(tmpRoot, "wd165d-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "b.mkv"), 400000);
    var item = MovieFile(pth);
    var e2 = MakeEnv(watched: false, item: item, data: data);
    var h = MakeHttpContext(e2.Svc, "/Items", "DELETE", queryIds: item.Id.ToString(), userId: e2.User.Id);
    Check("WD165d bulk unwatched -> blocked + Stub", BulkBlocked(e2.Svc, h).Count == 1 && Evaluate(e2.Svc, h, item.Id.ToString()).Kind == "Stub");
});

Test("WD165e explicit RequireWatched=true still gates season batches (preference preserved)", () =>
{
    var data = Path.Combine(tmpRoot, "wd165e-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show3"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 3"; season.Path = showDir;
    var ep = new FakeEpisode(); ep.Id = Guid.NewGuid(); ep.Name = "E1"; ep.ParentId = season.Id;
    ep.Path = BigFile(Path.Combine(showDir, "S03E01.mkv"), 400000);
    var children = new List<BaseItem> { ep };
    var env = MakeEnv(watched: false, item: season, data: data, cfg: c => c.RequireWatched = true, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (a, al, pu, sk, fl, pp) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()));
    Check("WD165e unwatched episode skipped, nothing archived", a == 0 && al == 0 && fl.Count == 0 && sk.Count == 1 && sk[0].Contains("not watched"),
        "a=" + a + " sk=" + string.Join("|", sk));
    Check("WD165e file kept", File.Exists(ep.Path));
});

// ================= batch mode decided BEFORE any mutation =================
// Rule: all regular -> archive; mixed -> archive regular, PRESERVE stubs; all archived ->
// purge eligible stubs. Disposable media throughout (real files under tmpRoot).

Test("BM166a season all-regular -> archive all", () =>
{
    var data = Path.Combine(tmpRoot, "bm166a-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2 };
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (a, al, pu, sk, fl, pp) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()));
    Check("BM166a archived 2, kept 0, purged 0", a == 2 && al == 0 && pu == 0 && sk.Count == 0 && fl.Count == 0 && pp.Count == 0,
        "a=" + a + " al=" + al + " pu=" + pu + " sk=" + string.Join("|", sk) + " fl=" + string.Join("|", fl));
    Check("BM166a both stubbed", StubFormat.Inspect(e1.Path).IsConfirmedStub && StubFormat.Inspect(e2.Path).IsConfirmedStub);
});

Test("BM166b season mixed (regular + archived) -> archive regular, PRESERVE the stub", () =>
{
    var data = Path.Combine(tmpRoot, "bm166b-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 2"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S02E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = Path.Combine(showDir, "S02E02.mkv");
    WriteStub(e2.Path, "opB166");
    var children = new List<BaseItem> { e1, e2 };
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    PutEntry(env.Reg, e2.Id.ToString(), e2.Path, "stubbed", "opB166");
    var (a, al, pu, sk, fl, pp) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()));
    Check("BM166b 1 archived, 1 kept, 0 purged", a == 1 && al == 1 && pu == 0 && fl.Count == 0,
        "a=" + a + " al=" + al + " pu=" + pu + " fl=" + string.Join("|", fl));
    Check("BM166b stub preserved on disk + state", StubFormat.Inspect(e2.Path).IsConfirmedStub && EntryState(env.Reg, e2.Path) == "stubbed");
    Check("BM166b regular now stubbed", StubFormat.Inspect(e1.Path).IsConfirmedStub);
});

Test("BM166c season all-archived -> purge all eligible stubs (single-container selection)", () =>
{
    var data = Path.Combine(tmpRoot, "bm166c-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 3"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = Path.Combine(showDir, "S03E01.mkv"); WriteStub(e1.Path, "opC1");
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = Path.Combine(showDir, "S03E02.mkv"); WriteStub(e2.Path, "opC2");
    var children = new List<BaseItem> { e1, e2 };
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    PutEntry(env.Reg, e1.Id.ToString(), e1.Path, "stubbed", "opC1");
    PutEntry(env.Reg, e2.Id.ToString(), e2.Path, "stubbed", "opC2");
    var (a, al, pu, sk, fl, pp) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()), allowPurge: true);
    Check("BM166c purged 2, archived 0, kept 0", pu == 2 && a == 0 && al == 0 && fl.Count == 0 && sk.Count == 0,
        "pu=" + pu + " a=" + a + " al=" + al + " fl=" + string.Join("|", fl));
    Check("BM166c stub files gone", !File.Exists(e1.Path) && !File.Exists(e2.Path));
    Check("BM166c tombstoned (re-requestable)", EntryState(env.Reg, e1.Path) == "deleted" && EntryState(env.Reg, e2.Path) == "deleted");
    Check("BM166c season dir preserved", Directory.Exists(showDir));
});

Test("BM166d bulk mixed -> regular archived, stub KEPT (never purged mid-mixed-batch)", () =>
{
    var data = Path.Combine(tmpRoot, "bm166d-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var mv1 = MovieFile(BigFile(Path.Combine(data, "m1.mkv"), 400000), "M1");
    var mv2 = MovieFile(Path.Combine(data, "m2.mkv"), "M2");
    WriteStub(mv2.Path, "opD166");
    var e2 = MakeEnv(item: mv1, data: data, libOverride: (m, a) =>
        m.Name == "GetItemList" ? (object)new List<BaseItem> { mv1, mv2 }
        : m.Name == "GetVirtualFolders" ? (object)VFs(data)
        : m.Name == "GetItemById" ? (a.Length > 0 && a[0] is Guid g ? (g == mv1.Id ? mv1 : g == mv2.Id ? mv2 : null) : null) : null);
    PutEntry(e2.Reg, mv2.Id.ToString(), mv2.Path, "stubbed", "opD166");
    var h = MakeHttpContext(e2.Svc, "/Items", "DELETE", queryIds: mv1.Id + "," + mv2.Id, userId: e2.User.Id);
    var res = RunBulk(e2.Svc, h, new[] { mv1.Id.ToString(), mv2.Id.ToString() });
    Check("BM166d honest 200 with KEPT line", BulkStatus(res) == 200 && BulkText(res).Contains("KEPT"), BulkText(res));
    Check("BM166d regular archived", StubFormat.Inspect(mv1.Path).IsConfirmedStub);
    Check("BM166d stub preserved (file + state)", StubFormat.Inspect(mv2.Path).IsConfirmedStub && EntryState(e2.Reg, mv2.Path) == "stubbed");
});

Test("BM166e bulk all-archived -> purge all eligible (clean 204)", () =>
{
    var data = Path.Combine(tmpRoot, "bm166e-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var mv1 = MovieFile(Path.Combine(data, "m1.mkv"), "M1"); WriteStub(mv1.Path, "opE1");
    var mv2 = MovieFile(Path.Combine(data, "m2.mkv"), "M2"); WriteStub(mv2.Path, "opE2");
    var e2 = MakeEnv(item: mv1, data: data, libOverride: (m, a) =>
        m.Name == "GetItemList" ? (object)new List<BaseItem> { mv1, mv2 }
        : m.Name == "GetVirtualFolders" ? (object)VFs(data)
        : m.Name == "GetItemById" ? (a.Length > 0 && a[0] is Guid g ? (g == mv1.Id ? mv1 : g == mv2.Id ? mv2 : null) : null) : null);
    PutEntry(e2.Reg, mv1.Id.ToString(), mv1.Path, "stubbed", "opE1");
    PutEntry(e2.Reg, mv2.Id.ToString(), mv2.Path, "stubbed", "opE2");
    var h = MakeHttpContext(e2.Svc, "/Items", "DELETE", queryIds: mv1.Id + "," + mv2.Id, userId: e2.User.Id);
    var res = RunBulk(e2.Svc, h, new[] { mv1.Id.ToString(), mv2.Id.ToString() });
    Check("BM166e clean 204", BulkStatus(res) == 204, BulkText(res) + " kind=" + res.GetType().Name);
    Check("BM166e both purged + tombstoned", !File.Exists(mv1.Path) && !File.Exists(mv2.Path)
        && EntryState(e2.Reg, mv1.Path) == "deleted" && EntryState(e2.Reg, mv2.Path) == "deleted");
});

Test("BM166f bulk all-regular -> archive all (clean 204)", () =>
{
    var data = Path.Combine(tmpRoot, "bm166f-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var mv1 = MovieFile(BigFile(Path.Combine(data, "m1.mkv"), 400000), "M1");
    var mv2 = MovieFile(BigFile(Path.Combine(data, "m2.mkv"), 400000), "M2");
    var e2 = MakeEnv(item: mv1, data: data, libOverride: (m, a) =>
        m.Name == "GetItemList" ? (object)new List<BaseItem> { mv1, mv2 }
        : m.Name == "GetVirtualFolders" ? (object)VFs(data)
        : m.Name == "GetItemById" ? (a.Length > 0 && a[0] is Guid g ? (g == mv1.Id ? mv1 : g == mv2.Id ? mv2 : null) : null) : null);
    var h = MakeHttpContext(e2.Svc, "/Items", "DELETE", queryIds: mv1.Id + "," + mv2.Id, userId: e2.User.Id);
    var res = RunBulk(e2.Svc, h, new[] { mv1.Id.ToString(), mv2.Id.ToString() });
    Check("BM166f clean 204", BulkStatus(res) == 204, BulkText(res) + " kind=" + res.GetType().Name);
    Check("BM166f both archived", StubFormat.Inspect(mv1.Path).IsConfirmedStub && StubFormat.Inspect(mv2.Path).IsConfirmedStub
        && EntryState(e2.Reg, mv1.Path) == "stubbed" && EntryState(e2.Reg, mv2.Path) == "stubbed");
});

Test("BM166g all-archived selection + unauthorized item -> eligible purged, unauthorized untouched", () =>
{
    var data = Path.Combine(tmpRoot, "bm166g-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var mv1 = MovieFile(Path.Combine(data, "m1.mkv"), "M1"); WriteStub(mv1.Path, "opG1");
    var mv2 = MovieFile(Path.Combine(data, "m2.mkv"), "M2"); WriteStub(mv2.Path, "opG2");
    mv2.CanDeleteResult = false; // the caller could NOT natively delete mv2
    var e2 = MakeEnv(item: mv1, data: data, libOverride: (m, a) =>
        m.Name == "GetItemList" ? (object)new List<BaseItem> { mv1, mv2 }
        : m.Name == "GetVirtualFolders" ? (object)VFs(data)
        : m.Name == "GetItemById" ? (a.Length > 0 && a[0] is Guid g ? (g == mv1.Id ? mv1 : g == mv2.Id ? mv2 : null) : null) : null);
    PutEntry(e2.Reg, mv1.Id.ToString(), mv1.Path, "stubbed", "opG1");
    PutEntry(e2.Reg, mv2.Id.ToString(), mv2.Path, "stubbed", "opG2");
    var h = MakeHttpContext(e2.Svc, "/Items", "DELETE", queryIds: mv1.Id + "," + mv2.Id, userId: e2.User.Id);
    var res = RunBulk(e2.Svc, h, new[] { mv1.Id.ToString(), mv2.Id.ToString() });
    Check("BM166g eligible stub purged + tombstoned", !File.Exists(mv1.Path) && EntryState(e2.Reg, mv1.Path) == "deleted");
    Check("BM166g unauthorized stub untouched", File.Exists(mv2.Path) && EntryState(e2.Reg, mv2.Path) == "stubbed");
    Check("BM166g honest report of the untouched item", BulkStatus(res) == 200 && BulkText(res).Contains("outside archive scope"), BulkText(res));
});

Test("BM166h selection with a RESTORED file -> it counts as regular (archive), stub kept", () =>
{
    var data = Path.Combine(tmpRoot, "bm166h-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var mv1 = MovieFile(BigFile(Path.Combine(data, "m1.mkv"), 400000), "M1"); // real media back at the path
    var mv2 = MovieFile(Path.Combine(data, "m2.mkv"), "M2"); WriteStub(mv2.Path, "opH2");
    var e2 = MakeEnv(item: mv1, data: data, libOverride: (m, a) =>
        m.Name == "GetItemList" ? (object)new List<BaseItem> { mv1, mv2 }
        : m.Name == "GetVirtualFolders" ? (object)VFs(data)
        : m.Name == "GetItemById" ? (a.Length > 0 && a[0] is Guid g ? (g == mv1.Id ? mv1 : g == mv2.Id ? mv2 : null) : null) : null);
    PutEntry(e2.Reg, mv1.Id.ToString(), mv1.Path, "awaiting-restoration", "opH1");
    PutEntry(e2.Reg, mv2.Id.ToString(), mv2.Path, "stubbed", "opH2");
    var h = MakeHttpContext(e2.Svc, "/Items", "DELETE", queryIds: mv1.Id + "," + mv2.Id, userId: e2.User.Id);
    var res = RunBulk(e2.Svc, h, new[] { mv1.Id.ToString(), mv2.Id.ToString() });
    Check("BM166h honest 200 with KEPT line", BulkStatus(res) == 200 && BulkText(res).Contains("KEPT"), BulkText(res));
    Check("BM166h restored file re-archived (never purged)", StubFormat.Inspect(mv1.Path).IsConfirmedStub && EntryState(e2.Reg, mv1.Path) == "stubbed");
    Check("BM166h stub preserved", StubFormat.Inspect(mv2.Path).IsConfirmedStub && EntryState(e2.Reg, mv2.Path) == "stubbed");
});

Test("BM166i all-archived duplicate ids -> purged ONCE, second occurrence deduped", () =>
{
    var data = Path.Combine(tmpRoot, "bm166i-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var mv = MovieFile(Path.Combine(data, "m.mkv"), "M"); WriteStub(mv.Path, "opI166");
    var e2 = MakeEnv(item: mv, data: data);
    PutEntry(e2.Reg, mv.Id.ToString(), mv.Path, "stubbed", "opI166");
    var h = MakeHttpContext(e2.Svc, "/Items", "DELETE", queryIds: mv.Id + "," + mv.Id, userId: e2.User.Id);
    var res = RunBulk(e2.Svc, h, new[] { mv.Id.ToString(), mv.Id.ToString() });
    Check("BM166i purged once + dedupe reported", !File.Exists(mv.Path) && EntryState(e2.Reg, mv.Path) == "deleted"
        && BulkStatus(res) == 200 && BulkText(res).Contains("same file already handled"), BulkText(res));
});

// ================= Seerr fallback for TV + anime =================
// Movies keep the title-level behaviour; episodes (TV/anime) request the SPECIFIC
// season, deduped season-level, whole-season re-acquisition always stated, placeholder
// never removed when the season is unverifiable. Disposable media throughout.

Test("SR167p pure: season payload + season-level dedupe", () =>
{
    var jo = Newtonsoft.Json.Linq.JObject.Parse(SeerrClient.BuildRequestPayloadTv("1001", 2));
    Check("SR167p payload: mediaType=tv, numeric mediaId, seasons [2], is4k=false",
        (string)jo["mediaType"] == "tv" && (int)jo["mediaId"] == 1001 && (int)jo["seasons"][0] == 2 && (bool)jo["is4k"] == false);
    var jo2 = Newtonsoft.Json.Linq.JObject.Parse(SeerrClient.BuildRequestPayloadTv("abc", 1));
    Check("SR167p payload: non-numeric id stays a string", (string)jo2["mediaId"] == "abc");
    List<Newtonsoft.Json.Linq.JObject> Ls(params string[] js) => js.Select(x => Newtonsoft.Json.Linq.JObject.Parse(x)).ToList();
    Check("SR167p dedupe: no requests / other-season request do not cover season 1",
        !SeerrClient.HasLiveRequestForSeason(null, 1) && !SeerrClient.HasLiveRequestForSeason(Ls(), 1) && !SeerrClient.HasLiveRequestForSeason(Ls("{\"status\":1,\"seasons\":[2]}"), 1));
    Check("SR167p dedupe: same-season live request covers; whole-series live request covers; declined never blocks",
        SeerrClient.HasLiveRequestForSeason(Ls("{\"status\":1,\"seasons\":[1]}"), 1)
        && SeerrClient.HasLiveRequestForSeason(Ls("{\"seasons\":[1,2]}"), 2)
        && SeerrClient.HasLiveRequestForSeason(Ls("{}"), 3)
        && !SeerrClient.HasLiveRequestForSeason(Ls("{\"status\":3,\"seasons\":[1]}"), 1));
    var seasons = SeerrClient.ParseSeasons(Newtonsoft.Json.Linq.JArray.Parse("[{\"seasonNumber\":1,\"status\":5},{\"seasonNumber\":2},{\"seasonNumber\":6,\"status\":6}]"));
    Check("SR167p seasons parsed (number + optional status)", seasons.Count == 3 && seasons[0].Number == 1 && seasons[0].Status == 5 && seasons[1].Status == null && seasons[2].Number == 6 && seasons[2].Status == 6);
    Check("SR167p seasons: garbage/null never throws", SeerrClient.ParseSeasons(null).Count == 0 && SeerrClient.ParseSeasons(Newtonsoft.Json.Linq.JArray.Parse("[\"x\",7]")).Count == 1);
});

// shared setup for the service-level season tests: stubbed episode + Seerr fake
void SeerrEpFactory(StubService svc, string tvJson, Func<System.Net.Http.HttpRequestMessage, System.Net.Http.HttpResponseMessage> postHandler, List<string> posts, List<string> bodies)
{
    svc.SeerrClientFactory = (u, k) =>
    {
        var c = new SeerrClient(u, k);
        c.Sender = req =>
        {
            if (req.Method == System.Net.Http.HttpMethod.Get) return ArrOk(tvJson);
            posts.Add(req.RequestUri.PathAndQuery);
            bodies.Add(req.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            return postHandler(req);
        };
        return c;
    };
}

(Env Env, FakeEpisode Ep, StubRegistry Reg, string Path) SeerrEpEnv(string data, string seriesName, string tmdb, int? season, string opId, string state = "stubbed", bool writeStub = true, Action<PluginConfiguration> extra = null)
{
    Directory.CreateDirectory(data);
    var showDir = Path.Combine(data, seriesName); Directory.CreateDirectory(showDir);
    var pth = Path.Combine(showDir, (season == null ? "S00" : "S0" + season) + "E01.mkv");
    if (writeStub) WriteStub(pth, opId);
    var series = new FakeSeries { Id = Guid.NewGuid(), Name = seriesName };
    series.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = tmdb };
    var seasonItem = new FakeSeason { Id = Guid.NewGuid(), ParentId = series.Id };
    var ep = new FakeEpisode { Id = Guid.NewGuid(), Name = "E1", ParentId = seasonItem.Id, IndexNumber = 1, ParentIndexNumber = season, Path = pth };
    var reg = new StubRegistry(data);
    reg.Put(new StubEntry { ItemId = ep.Id.ToString(), Title = seriesName + " - S01E01", Path = pth, State = state, OpId = opId, Kind = "episode", SeriesName = seriesName, EpisodeText = "S01E01", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var env = MakeEnv(item: ep, data: data, reg: reg, cfg: c => { c.RestoreOnPlayback = true; c.SeerrEnabled = true; c.SeerrUrl = "http://seerr.test"; c.SeerrApiKey = "sk"; extra?.Invoke(c); },
        libOverride: (m, a) =>
        {
            if (m.Name == "GetItemList") return new List<BaseItem> { ep }; // the item-type-filtered wrapper (UnstubItem resolves opItem through it)
            if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == ep.Id ? (BaseItem)ep : g == seasonItem.Id ? seasonItem : g == series.Id ? series : null) : null;
            if (m.Name == "GetVirtualFolders") return VFs(data);
            return null;
        });
    return (env, ep, reg, pth);
}
System.Net.Http.HttpResponseMessage SeerrCreated(System.Net.Http.HttpRequestMessage req) =>
    new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Created);

Test("SR167a episode play + no Sonarr -> Seerr requests the SPECIFIC season (whole season stated)", () =>
{
    var (env, ep, reg, pth) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167a-" + Guid.NewGuid().ToString("N")), "Show A", "1001", 1, "opSA");
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(env.Svc, "{\"title\":\"Show A\",\"mediaStatus\":5,\"requests\":[],\"seasons\":[{\"seasonNumber\":1,\"status\":5}]}", SeerrCreated, posts, bodies);
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(ep, env.User.Id);
    Check("SR167a accepted via Seerr", ok, msg);
    var jo = bodies.Count == 1 ? Newtonsoft.Json.Linq.JObject.Parse(bodies[0]) : null;
    Check("SR167a POST /api/v1/request, mediaType=tv, seasons [1]", posts.Count == 1 && posts[0].Contains("/api/v1/request")
        && jo != null && (string)jo["mediaType"] == "tv" && (int)jo["mediaId"] == 1001 && (int)jo["seasons"][0] == 1, string.Join("|", posts) + " " + string.Join("|", bodies));
    Check("SR167a placeholder removed + whole-season caveat stated", !File.Exists(pth) && (msg ?? "").Contains("whole season"), msg);
    Check("SR167a state awaiting-restoration", EntryState(reg, pth) == "awaiting-restoration", EntryState(reg, pth));
});

Test("SR167b direct Sonarr configured AND matched -> Seerr NEVER consulted (preference kept)", () =>
{
    var (env, ep, reg, pth) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167b-" + Guid.NewGuid().ToString("N")), "Show B", "1002", 1, "opSB", extra: c => { c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; });
    // give the entry a live Sonarr match
    reg.Mutate(ep.Id.ToString(), x => { x.SonarrSeriesId = 7; x.SonarrEpisodeIds = "11"; });
    reg.Save();
    var folder = Path.GetDirectoryName(pth).Replace('\\', '/');
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        if (m == "GET" && q.StartsWith("/api/v3/episode/11")) return ArrOk("{\"id\":11,\"monitored\":true,\"seasonNumber\":1,\"episodeNumber\":1,\"series\":{\"id\":7,\"path\":\"" + folder + "\"},\"episodeFileId\":21}");
        if (m == "GET" && q.StartsWith("/api/v3/episodefile/21")) return ArrOk("{\"id\":21,\"path\":\"" + folder + "/S01E01.mkv\"}");
        if (m == "PUT") return ArrOk("{\"id\":11}");
        return ArrOk("[]");
    };
    var seerrCalls = new List<string>();
    env.Svc.SeerrClientFactory = (u, k) => { var c = new SeerrClient(u, k); c.Sender = req => { seerrCalls.Add(req.Method + " " + req.RequestUri.PathAndQuery); return ArrOk("{\"mediaStatus\":5}"); }; return c; };
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(ep, env.User.Id);
    Check("SR167b direct Sonarr path restored the episode", ok && !File.Exists(pth), msg);
    Check("SR167b Seerr never touched (preference for direct provider)", seerrCalls.Count == 0, string.Join("|", seerrCalls));
});

Test("SR167c/d/e season-level dedupe: same season, other season, whole-series live request", () =>
{
    // same season already live -> NO duplicate, still ok, placeholder removed
    var (env, ep, reg, pth) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167c-" + Guid.NewGuid().ToString("N")), "Show C", "1003", 1, "opSC");
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(env.Svc, "{\"title\":\"Show C\",\"mediaStatus\":5,\"requests\":[{\"status\":1,\"seasons\":[1]}]}", SeerrCreated, posts, bodies);
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(ep, env.User.Id);
    Check("SR167c live same-season request: no POST, accepted, stub removed", ok && posts.Count == 0 && !File.Exists(pth) && (msg ?? "").Contains("no duplicate"), msg);
    // different season live -> a NEW request for season 2 goes out
    var (env2, ep2, reg2, pth2) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167d-" + Guid.NewGuid().ToString("N")), "Show D", "1004", 2, "opSD");
    var bodies2 = new List<string>(); var posts2 = new List<string>();
    SeerrEpFactory(env2.Svc, "{\"title\":\"Show D\",\"mediaStatus\":5,\"requests\":[{\"status\":1,\"seasons\":[1]}]}", SeerrCreated, posts2, bodies2);
    var (ok2, msg2) = env2.Svc.RequestRestorationOnPlayback(ep2, env2.User.Id);
    var jo2 = bodies2.Count == 1 ? Newtonsoft.Json.Linq.JObject.Parse(bodies2[0]) : null;
    Check("SR167d other-season live request does NOT dedupe season 2", ok2 && posts2.Count == 1 && jo2 != null && (int)jo2["seasons"][0] == 2, msg2);
    // whole-series live request (no seasons) covers every season -> no duplicate
    var (env3, ep3, reg3, pth3) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167e-" + Guid.NewGuid().ToString("N")), "Show E", "1005", 1, "opSE");
    var bodies3 = new List<string>(); var posts3 = new List<string>();
    SeerrEpFactory(env3.Svc, "{\"title\":\"Show E\",\"mediaStatus\":5,\"requests\":[{\"status\":2}]}", SeerrCreated, posts3, bodies3);
    var (ok3, msg3) = env3.Svc.RequestRestorationOnPlayback(ep3, env3.User.Id);
    Check("SR167e whole-series live request covers the season (never re-requested)", ok3 && posts3.Count == 0 && (msg3 ?? "").Contains("no duplicate"), msg3);
});

Test("SR167f blocklisted series -> stub STAYS, no request", () =>
{
    var (env, ep, reg, pth) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167f-" + Guid.NewGuid().ToString("N")), "Show F", "1006", 1, "opSF");
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(env.Svc, "{\"title\":\"Show F\",\"mediaStatus\":6,\"requests\":[],\"seasons\":[{\"seasonNumber\":1}]}", SeerrCreated, posts, bodies);
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(ep, env.User.Id);
    Check("SR167f refused + placeholder untouched", !ok && posts.Count == 0 && File.Exists(pth) && StubFormat.Inspect(pth).IsConfirmedStub && (msg ?? "").Contains("stub stays"), msg);
});

Test("SR167g season-level requestability: previously-available season proceeds; unlisted season fails closed", () =>
{
    // season 1 previously AVAILABLE -> still requestable (Seerr accepts AVAILABLE)
    var (env, ep, reg, pth) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167g1-" + Guid.NewGuid().ToString("N")), "Show G1", "1007", 1, "opSG1");
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(env.Svc, "{\"title\":\"Show G1\",\"mediaStatus\":5,\"requests\":[],\"seasons\":[{\"seasonNumber\":1,\"status\":5},{\"seasonNumber\":2,\"status\":5}]}", SeerrCreated, posts, bodies);
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(ep, env.User.Id);
    Check("SR167g previously-available season is re-requestable", ok && posts.Count == 1 && !File.Exists(pth), msg);
    // Seerr lists the seasons but NOT season 1 -> fail closed, stub stays
    var (env2, ep2, reg2, pth2) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167g2-" + Guid.NewGuid().ToString("N")), "Show G2", "1008", 1, "opSG2");
    var bodies2 = new List<string>(); var posts2 = new List<string>();
    SeerrEpFactory(env2.Svc, "{\"title\":\"Show G2\",\"mediaStatus\":5,\"requests\":[],\"seasons\":[{\"seasonNumber\":2}]}", SeerrCreated, posts2, bodies2);
    var (ok2, msg2) = env2.Svc.RequestRestorationOnPlayback(ep2, env2.User.Id);
    Check("SR167g unlisted season refuses + placeholder untouched", !ok2 && posts2.Count == 0 && File.Exists(pth2) && StubFormat.Inspect(pth2).IsConfirmedStub && (msg2 ?? "").Contains("not requestable"), msg2);
    // season-level BLOCKLISTED while the series is fine -> refuse
    var (env3, ep3, reg3, pth3) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167g3-" + Guid.NewGuid().ToString("N")), "Show G3", "1009", 2, "opSG3");
    var bodies3 = new List<string>(); var posts3 = new List<string>();
    SeerrEpFactory(env3.Svc, "{\"title\":\"Show G3\",\"mediaStatus\":5,\"requests\":[],\"seasons\":[{\"seasonNumber\":1,\"status\":5},{\"seasonNumber\":2,\"status\":6}]}", SeerrCreated, posts3, bodies3);
    var (ok3, msg3) = env3.Svc.RequestRestorationOnPlayback(ep3, env3.User.Id);
    Check("SR167g blocklisted SEASON refuses + placeholder untouched", !ok3 && posts3.Count == 0 && File.Exists(pth3) && (msg3 ?? "").Contains("stub stays"), msg3);
});

Test("SR167h/i identity + season number fail closed (stub stays)", () =>
{
    // no season number on the episode -> Seerr cannot target a season
    var (env, ep, reg, pth) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167h-" + Guid.NewGuid().ToString("N")), "Show H", "1010", null, "opSH");
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(env.Svc, "{\"title\":\"Show H\",\"mediaStatus\":5,\"requests\":[]}", SeerrCreated, posts, bodies);
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(ep, env.User.Id);
    Check("SR167h unknown season refuses + placeholder untouched", !ok && posts.Count == 0 && File.Exists(pth) && (msg ?? "").Contains("season"), msg);
    // Seerr's jellyfinMediaId points at a DIFFERENT series -> identity unverifiable
    var (env2, ep2, reg2, pth2) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167i-" + Guid.NewGuid().ToString("N")), "Show I", "1011", 1, "opSI");
    var bodies2 = new List<string>(); var posts2 = new List<string>();
    SeerrEpFactory(env2.Svc, "{\"title\":\"Show I\",\"mediaStatus\":5,\"jellyfinMediaId\":\"" + Guid.NewGuid() + "\",\"requests\":[]}", SeerrCreated, posts2, bodies2);
    var (ok2, msg2) = env2.Svc.RequestRestorationOnPlayback(ep2, env2.User.Id);
    Check("SR167i mismatched series identity refuses + placeholder untouched", !ok2 && posts2.Count == 0 && File.Exists(pth2) && (msg2 ?? "").Contains("different series"), msg2);
});

Test("SR167j Unarchive retry re-runs the SEASON request (episodes), honest on failure", () =>
{
    var (env, ep, reg, pth) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167j-" + Guid.NewGuid().ToString("N")), "Show J", "1012", 1, "opSJ", state: "awaiting-restoration", writeStub: false);
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(env.Svc, "{\"title\":\"Show J\",\"mediaStatus\":5,\"requests\":[]}", SeerrCreated, posts, bodies);
    var (ok, msg) = env.Svc.UnstubItem(ep.Id.ToString());
    var jo = bodies.Count == 1 ? Newtonsoft.Json.Linq.JObject.Parse(bodies[0]) : null;
    Check("SR167j retry POSTed the season request + honest success", ok && posts.Count == 1 && jo != null && (int)jo["seasons"][0] == 1 && (msg ?? "").Contains("Seerr"), msg);
    // same retry, Seerr refuses -> honest failure, state untouched
    var (env2, ep2, reg2, pth2) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167j2-" + Guid.NewGuid().ToString("N")), "Show J2", "1013", 1, "opSJ2", state: "awaiting-restoration", writeStub: false);
    var bodies2 = new List<string>(); var posts2 = new List<string>();
    SeerrEpFactory(env2.Svc, "{\"title\":\"Show J2\",\"mediaStatus\":5,\"requests\":[]}", req => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Forbidden), posts2, bodies2);
    var (ok2, msg2) = env2.Svc.UnstubItem(ep2.Id.ToString());
    Check("SR167j refused retry stays honest (state untouched)", !ok2 && (msg2 ?? "").Contains("Seerr re-request FAILED") && EntryState(reg2, pth2) == "awaiting-restoration", msg2);
    // shared multi-episode file stays manual even with Seerr on
    var (env3, ep3, reg3, pth3) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167j3-" + Guid.NewGuid().ToString("N")), "Show J3", "1014", 1, "opSJ3", state: "awaiting-restoration", writeStub: false);
    reg3.Mutate(ep3.Id.ToString(), x => x.SonarrSharedFile = true);
    reg3.Save();
    var bodies3 = new List<string>(); var posts3 = new List<string>();
    SeerrEpFactory(env3.Svc, "{\"title\":\"Show J3\",\"mediaStatus\":5,\"requests\":[]}", SeerrCreated, posts3, bodies3);
    var (ok3, msg3) = env3.Svc.UnstubItem(ep3.Id.ToString());
    Check("SR167j shared file never rides the Seerr season fallback", !ok3 && posts3.Count == 0, msg3);
});

Test("SR167k anime episode (Seerr/Sonarr treat anime as TV) -> season request works", () =>
{
    var (env, ep, reg, pth) = SeerrEpEnv(Path.Combine(tmpRoot, "sr167k-" + Guid.NewGuid().ToString("N")), "Some Anime 2nd Season", "2001", 2, "opSK");
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(env.Svc, "{\"name\":\"Some Anime 2nd Season\",\"mediaStatus\":4,\"requests\":[],\"seasons\":[{\"seasonNumber\":1,\"status\":5},{\"seasonNumber\":2,\"status\":4}]}", SeerrCreated, posts, bodies);
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(ep, env.User.Id);
    var jo = bodies.Count == 1 ? Newtonsoft.Json.Linq.JObject.Parse(bodies[0]) : null;
    Check("SR167k anime season 2 requested (mediaId=2001, seasons [2])", ok && posts.Count == 1 && jo != null && (int)jo["mediaId"] == 2001 && (int)jo["seasons"][0] == 2, msg + " " + string.Join("|", bodies));
    Check("SR167k whole-season caveat stated", (msg ?? "").Contains("whole season"), msg);
});

// ============ Seerr season/dedupe regressions ============
// Pinned regressions: (a) season dedupe ignored object-form request
// seasons; (b) the episode Seerr retry could not resolve its own identity when
// re-monitor is off; (c) the bulk dedupe key is now the NORMALIZED path.

Test("SR168a season dedupe matches object-form seasons too (ParseSeasons shapes)", () =>
{
    List<Newtonsoft.Json.Linq.JObject> Ls(params string[] js) => js.Select(x => Newtonsoft.Json.Linq.JObject.Parse(x)).ToList();
    Check("SR168a object-form live season request covers (was the gap)",
        SeerrClient.HasLiveRequestForSeason(Ls("{\"status\":1,\"seasons\":[{\"seasonNumber\":1}]}"), 1));
    Check("SR168a object-form other season does not cover; declined never blocks",
        !SeerrClient.HasLiveRequestForSeason(Ls("{\"seasons\":[{\"seasonNumber\":2}]}"), 1)
        && !SeerrClient.HasLiveRequestForSeason(Ls("{\"status\":3,\"seasons\":[{\"seasonNumber\":1}]}"), 1));
    Check("SR168a unreadable season list fails closed (covers)",
        SeerrClient.HasLiveRequestForSeason(Ls("{\"seasons\":[\"x\"]}"), 1));
});

Test("SR168b episode Seerr retry resolves its own identity with re-monitor off", () =>
{
    var (env, ep, reg, pth) = SeerrEpEnv(Path.Combine(tmpRoot, "sr168b-" + Guid.NewGuid().ToString("N")), "Show Sweep", "3001", 1, "opSS", state: "awaiting-restoration", writeStub: false, extra: c => c.RemonitorOnUnstub = false);
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(env.Svc, "{\"title\":\"Show Sweep\",\"mediaStatus\":5,\"requests\":[]}", SeerrCreated, posts, bodies);
    var (ok, msg) = env.Svc.UnstubItem(ep.Id.ToString());
    var jo = bodies.Count == 1 ? Newtonsoft.Json.Linq.JObject.Parse(bodies[0]) : null;
    Check("SR168b retry POSTs the season request (opItem self-resolved)", ok && posts.Count == 1 && jo != null && (int)jo["mediaId"] == 3001 && (int)jo["seasons"][0] == 1, msg + " " + string.Join("|", bodies));
});

Test("SR168d shared multi-episode file never rides the Seerr PLAYBACK fallback either", () =>
{
    var (env, ep, reg, pth) = SeerrEpEnv(Path.Combine(tmpRoot, "sr168d-" + Guid.NewGuid().ToString("N")), "Show Shared", "4001", 1, "opSHD");
    reg.Mutate(ep.Id.ToString(), x => x.SonarrSharedFile = true);
    reg.Save();
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(env.Svc, "{\"title\":\"Show Shared\",\"mediaStatus\":5,\"requests\":[]}", SeerrCreated, posts, bodies);
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(ep, env.User.Id);
    Check("SR168d shared file refused at play + placeholder untouched", !ok && posts.Count == 0 && File.Exists(pth) && StubFormat.Inspect(pth).IsConfirmedStub && (msg ?? "").Contains("stub stays"), msg);
});

Test("SR168c bulk dedupe key is the normalized path (spelling-safe)", () =>
{
    var f = Path.Combine(tmpRoot, "sr168c-" + Guid.NewGuid().ToString("N") + ".mkv");
    File.WriteAllBytes(f, new byte[16]);
    var mi = typeof(StubService).GetMethod("NormalizePath", BindingFlags.NonPublic | BindingFlags.Static);
    var n1 = (string)mi.Invoke(null, new object[] { f });
    var n2 = (string)mi.Invoke(null, new object[] { f.ToUpperInvariant() });
    if (OperatingSystem.IsWindows())
        Check("SR168c same file, different spelling -> one dedupe key", n1 == n2, n1 + " | " + n2);
    else
        // case-sensitive filesystem: a differently-spelled path is a DIFFERENT file -
        // the dedupe key must never collapse two files into one action.
        Check("SR168c case-sensitive FS: different spelling -> distinct dedupe keys", n1 != n2, n1 + " | " + n2);
});

// ============ Seerr identity & purge regressions ============
// Pinned regressions: (1) batch authorization reaches the
// archived children AND PurgeItemForUser re-checks itself; (2) purge-only mode must be
// positively established (protected/skipped/unverifiable children veto it); (3) episodes
// never ride their own TMDB id; (4) the Seerr identity is persisted before the placeholder
// is removed (retry survives a dropped item; tombstone Reacquire gets the Seerr fallback);
// (5) the shared-file verdict is FRESH at every Seerr restore gate.

Test("SR169a an episode NEVER rides its own TMDB id - the parent series decides", () =>
{
    var (env, ep, reg, pth) = SeerrEpEnv(Path.Combine(tmpRoot, "sr169a-" + Guid.NewGuid().ToString("N")), "Show Epgtmdb", "5001", 1, "opSA9");
    ep.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "9999" }; // the episode's OWN tmdb id - must be ignored
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(env.Svc, "{\"title\":\"Show Epgtmdb\",\"mediaStatus\":5,\"requests\":[]}", SeerrCreated, posts, bodies);
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(ep, env.User.Id);
    var jo = bodies.Count == 1 ? Newtonsoft.Json.Linq.JObject.Parse(bodies[0]) : null;
    Check("SR169a Seerr request targets the SERIES tmdb (5001), never the episode's own (9999)",
        ok && posts.Count == 1 && jo != null && (int)jo["mediaId"] == 5001 && (int)jo["seasons"][0] == 1, msg + " " + string.Join("|", bodies));
});

Test("SR169b Seerr identity persisted before removal - the season retry works after Jellyfin drops the item", () =>
{
    var data = Path.Combine(tmpRoot, "sr169b-" + Guid.NewGuid().ToString("N"));
    var gone = false;
    Directory.CreateDirectory(data);
    var showDir = Path.Combine(data, "Show Persist"); Directory.CreateDirectory(showDir);
    var pth = Path.Combine(showDir, "S01E01.mkv");
    WriteStub(pth, "opSP");
    var series = new FakeSeries { Id = Guid.NewGuid(), Name = "Show Persist" };
    series.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "5002" };
    var seasonItem = new FakeSeason { Id = Guid.NewGuid(), ParentId = series.Id };
    var ep = new FakeEpisode { Id = Guid.NewGuid(), Name = "E1", ParentId = seasonItem.Id, IndexNumber = 1, ParentIndexNumber = 1, Path = pth };
    var reg = new StubRegistry(data);
    reg.Put(new StubEntry { ItemId = ep.Id.ToString(), Title = "Show Persist - S01E01", Path = pth, State = "stubbed", OpId = "opSP", Kind = "episode", SeriesName = "Show Persist", EpisodeText = "S01E01", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var env = MakeEnv(item: ep, data: data, reg: reg, cfg: c => { c.RestoreOnPlayback = true; c.SeerrEnabled = true; c.SeerrUrl = "http://seerr.test"; c.SeerrApiKey = "sk"; },
        libOverride: (m, a) =>
        {
            if (m.Name == "GetItemList") return gone ? new List<BaseItem>() : new List<BaseItem> { ep };
            if (m.Name == "GetItemById") return (!gone && a.Length > 0 && a[0] is Guid g) ? (g == ep.Id ? (BaseItem)ep : g == seasonItem.Id ? seasonItem : g == series.Id ? series : null) : null;
            if (m.Name == "GetVirtualFolders") return VFs(data);
            return null;
        });
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(env.Svc, "{\"title\":\"Show Persist\",\"mediaStatus\":5,\"requests\":[]}", SeerrCreated, posts, bodies);
    var (ok1, m1) = env.Svc.UnstubItem(ep.Id.ToString(), false);
    var ent = reg.FindByItem(ep.Id.ToString());
    Check("SR169b first Unarchive removes + persists tmdb/season BEFORE removal", ok1 && ent != null && ent.SeerrTmdbId == "5002" && ent.SeerrSeason == 1, m1 + " tmdb=" + ent?.SeerrTmdbId + " season=" + ent?.SeerrSeason);
    gone = true; // Jellyfin drops the item (library scan / user delete)
    var (ok2, m2) = env.Svc.UnstubItem(ep.Id.ToString(), false);
    var jo = bodies.Count == 1 ? Newtonsoft.Json.Linq.JObject.Parse(bodies[0]) : null;
    Check("SR169b retry WITHOUT the item still re-requests the season (persisted identity)", ok2 && posts.Count == 1 && jo != null && (int)jo["mediaId"] == 5002 && (int)jo["seasons"][0] == 1, m2 + " " + string.Join("|", bodies));
});

Test("SR169c movie identity persisted before removal - the retry re-requests the title after the item drops", () =>
{
    var data = Path.Combine(tmpRoot, "sr169c-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "movie.mkv"), 400000);
    var mv = MovieFile(pth, "Movie Persist");
    mv.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "7777" };
    var gone = false;
    var e2 = MakeEnv(item: mv, data: data, cfg: c => { c.SeerrEnabled = true; c.SeerrUrl = "http://seerr.test"; c.SeerrApiKey = "sk"; },
        libOverride: (m, a) =>
        {
            if (m.Name == "GetItemList") return gone ? new List<BaseItem>() : new List<BaseItem> { mv };
            if (m.Name == "GetVirtualFolders") return VFs(data);
            if (m.Name == "GetItemById") return (!gone && a.Length > 0 && a[0] is Guid g && g == mv.Id) ? (BaseItem)mv : null;
            return null;
        });
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(e2.Svc, "{\"title\":\"Movie Persist\",\"mediaStatus\":5,\"requests\":[]}", SeerrCreated, posts, bodies);
    var (okA, mA) = e2.Svc.StubItemCore(mv);
    var (okU, mU) = e2.Svc.UnstubItem(mv.Id.ToString(), false);
    var ent = e2.Reg.FindByItem(mv.Id.ToString());
    Check("SR169c Unarchive persists the movie tmdb before removal", okA && okU && ent != null && ent.SeerrTmdbId == "7777", mA + " / " + mU + " tmdb=" + ent?.SeerrTmdbId);
    gone = true;
    var (okR, mR) = e2.Svc.UnstubItem(mv.Id.ToString(), false);
    var jo = bodies.Count == 1 ? Newtonsoft.Json.Linq.JObject.Parse(bodies[0]) : null;
    Check("SR169c retry without the item re-requests the MOVIE title via Seerr (persisted tmdb)", okR && posts.Count == 1 && jo != null && (string)jo["mediaType"] == "movie" && (int)jo["mediaId"] == 7777, mR + " " + string.Join("|", bodies));
});

Test("SR169d tombstone Reacquire uses the agreed Seerr fallback (episode season + purged movie after the item drops)", () =>
{
    // episode tombstone, item still in the library: Seerr season request, state -> re-requested
    var (env, ep, reg, pth) = SeerrEpEnv(Path.Combine(tmpRoot, "sr169d1-" + Guid.NewGuid().ToString("N")), "Show Tomb", "6001", 1, "opST", state: "deleted", writeStub: false);
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(env.Svc, "{\"title\":\"Show Tomb\",\"mediaStatus\":5,\"requests\":[]}", SeerrCreated, posts, bodies);
    var (ok, msg) = env.Svc.Reacquire(ep.Id.ToString());
    var jo = bodies.Count == 1 ? Newtonsoft.Json.Linq.JObject.Parse(bodies[0]) : null;
    Check("SR169d episode tombstone re-requested via Seerr (season 1, whole season stated)",
        ok && posts.Count == 1 && jo != null && (int)jo["mediaId"] == 6001 && (int)jo["seasons"][0] == 1 && (msg ?? "").Contains("whole season"), msg + " " + string.Join("|", bodies));
    Check("SR169d state committed re-requested", EntryState(reg, pth) == "re-requested", EntryState(reg, pth) ?? "null");
    // movie: purge persists the identity; after the item drops, Reacquire falls back to Seerr
    var data = Path.Combine(tmpRoot, "sr169d2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth2 = Path.Combine(data, "tomb.mkv");
    WriteStub(pth2, "opST2");
    var mv = MovieFile(pth2, "Movie Tomb");
    mv.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "8888" };
    var gone2 = false;
    var e2 = MakeEnv(item: mv, data: data, cfg: c => { c.SeerrEnabled = true; c.SeerrUrl = "http://seerr.test"; c.SeerrApiKey = "sk"; },
        libOverride: (m, a) =>
        {
            if (m.Name == "GetItemList") return gone2 ? new List<BaseItem>() : new List<BaseItem> { mv };
            if (m.Name == "GetVirtualFolders") return VFs(data);
            if (m.Name == "GetItemById") return (!gone2 && a.Length > 0 && a[0] is Guid g && g == mv.Id) ? (BaseItem)mv : null;
            return null;
        });
    PutEntry(e2.Reg, mv.Id.ToString(), pth2, "stubbed", "opST2");
    var (okP, mP) = e2.Svc.PurgeItemForUser(mv.Id.ToString(), Initiator.FromUser(e2.User.Id.ToString()));
    var ent2 = e2.Reg.FindByItem(mv.Id.ToString());
    Check("SR169d purge persists the identity before the tombstone", okP && ent2 != null && ent2.State == "deleted" && ent2.SeerrTmdbId == "8888", mP + " tmdb=" + ent2?.SeerrTmdbId);
    gone2 = true;
    var bodies2 = new List<string>(); var posts2 = new List<string>();
    SeerrEpFactory(e2.Svc, "{\"title\":\"Movie Tomb\",\"mediaStatus\":5,\"requests\":[]}", SeerrCreated, posts2, bodies2);
    var (okR2, mR2) = e2.Svc.Reacquire(mv.Id.ToString());
    var jo2 = bodies2.Count == 1 ? Newtonsoft.Json.Linq.JObject.Parse(bodies2[0]) : null;
    Check("SR169d movie tombstone after the item drops re-requests via Seerr (persisted tmdb)",
        okR2 && posts2.Count == 1 && jo2 != null && (string)jo2["mediaType"] == "movie" && (int)jo2["mediaId"] == 8888, mR2 + " " + string.Join("|", posts2));
    Check("SR169d state re-requested", EntryState(e2.Reg, pth2) == "re-requested", EntryState(e2.Reg, pth2) ?? "null");
});

Test("SR169e the shared-file verdict is FRESH - a stale 'not shared' copy never greenlights Seerr", () =>
{
    var data = Path.Combine(tmpRoot, "sr169e-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var showDir = Path.Combine(data, "Shared Fresh"); Directory.CreateDirectory(showDir);
    var pth = Path.Combine(showDir, "S01E01.mkv");
    WriteStub(pth, "opSF");
    var series = new FakeSeries { Id = Guid.NewGuid(), Name = "Shared Fresh" };
    series.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "5003" };
    var seasonItem = new FakeSeason { Id = Guid.NewGuid(), ParentId = series.Id };
    var ep = new FakeEpisode { Id = Guid.NewGuid(), Name = "E1", ParentId = seasonItem.Id, IndexNumber = 1, ParentIndexNumber = 1, Path = pth };
    var ep2 = new FakeEpisode { Id = Guid.NewGuid(), Name = "E2", ParentId = seasonItem.Id, IndexNumber = 2, ParentIndexNumber = 1, Path = pth }; // SAME file
    var reg = new StubRegistry(data);
    reg.Put(new StubEntry { ItemId = ep.Id.ToString(), Title = "Shared Fresh - S01E01", Path = pth, State = "stubbed", OpId = "opSF", Kind = "episode", SeriesName = "Shared Fresh", EpisodeText = "S01E01", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var env = MakeEnv(item: ep, data: data, reg: reg, cfg: c => { c.RestoreOnPlayback = true; c.SeerrEnabled = true; c.SeerrUrl = "http://seerr.test"; c.SeerrApiKey = "sk"; },
        libOverride: (m, a) =>
        {
            if (m.Name == "GetItemList") return new List<BaseItem> { ep, ep2 }; // the library sees TWO items on the file - the registry copy says nothing
            if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == ep.Id ? (BaseItem)ep : g == seasonItem.Id ? seasonItem : g == series.Id ? series : null) : null;
            if (m.Name == "GetVirtualFolders") return VFs(data);
            return null;
        });
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(env.Svc, "{\"title\":\"Shared Fresh\",\"mediaStatus\":5,\"requests\":[]}", SeerrCreated, posts, bodies);
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(ep, env.User.Id);
    Check("SR169e playback Seerr refuses on the FRESH shared verdict (stub stays, no request)",
        !ok && posts.Count == 0 && File.Exists(pth) && StubFormat.Inspect(pth).IsConfirmedStub && (msg ?? "").Contains("stub stays"), msg);
    Check("SR169e state still stubbed", EntryState(reg, pth) == "stubbed", EntryState(reg, pth) ?? "null");
});

Test("SR169f a vouched stub the user cannot delete is never purged by a container batch - and vetoes purge-only mode", () =>
{
    var data = Path.Combine(tmpRoot, "sr169f-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show Auth"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = Path.Combine(showDir, "S01E01.mkv"); WriteStub(e1.Path, "opAF1");
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = Path.Combine(showDir, "S01E02.mkv"); WriteStub(e2.Path, "opAF2");
    e2.CanDeleteResult = false; // the initiating user could NOT natively delete E2's file
    var children = new List<BaseItem> { e1, e2 };
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    PutEntry(env.Reg, e1.Id.ToString(), e1.Path, "stubbed", "opAF1");
    PutEntry(env.Reg, e2.Id.ToString(), e2.Path, "stubbed", "opAF2");
    var (a, al, pu, sk, fl, pp) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()), allowPurge: true);
    Check("SR169f nothing purged: the undelete-able stub vetoes purge-only mode", pu == 0 && a == 0, "pu=" + pu + " a=" + a);
    Check("SR169f the undelete-able child skipped with the honest reason", sk.Any(s => s.Contains("E2") && s.Contains("cannot delete")), string.Join(" | ", sk));
    Check("SR169f the deletable sibling PRESERVED (mixed selection)", al == 1 && File.Exists(e1.Path) && StubFormat.Inspect(e1.Path).IsConfirmedStub && EntryState(env.Reg, e1.Path) == "stubbed", "al=" + al);
    Check("SR169f E2 untouched", File.Exists(e2.Path) && EntryState(env.Reg, e2.Path) == "stubbed");
});

Test("SR169g PurgeItemForUser never relies solely on the caller - access + CanDelete re-checked, fail closed", () =>
{
    var data = Path.Combine(tmpRoot, "sr169g-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "g.mkv"); WriteStub(pth, "opPG");
    var mv = MovieFile(pth, "G");
    var id = mv.Id.ToString();
    var envA = MakeEnv(item: mv, data: data);
    PutEntry(envA.Reg, id, pth, "stubbed", "opPG");
    mv.CanDeleteResult = false;
    var (okA, mA) = envA.Svc.PurgeItemForUser(id, Initiator.FromUser(envA.User.Id.ToString()));
    Check("SR169g CanDelete=false user refused, file + state intact", !okA && (mA ?? "").Contains("purge refused") && File.Exists(pth) && EntryState(envA.Reg, pth) == "stubbed", mA);
    var (okB, mB) = envA.Svc.PurgeItemForUser(id, Initiator.FromUser("no-such-user"));
    Check("SR169g unresolvable identity refused (fail closed)", !okB && (mB ?? "").Contains("purge refused"), mB);
    var envC = MakeEnv(item: mv, data: envA.Data, sees: _ => false);
    var (okC, mC) = envC.Svc.PurgeItemForUser(id, Initiator.FromUser(envC.User.Id.ToString()));
    Check("SR169g user without scoped access refused", !okC && (mC ?? "").Contains("purge refused"), mC);
    mv.CanDeleteResult = true;
    var (okD, mD) = envA.Svc.PurgeItemForUser(id, Initiator.FromUser(envA.User.Id.ToString()));
    Check("SR169g the authorized user still purges (tombstoned)", okD && !File.Exists(pth) && EntryState(envA.Reg, pth) == "deleted", mD);
});

Test("SR169h protected regular videos veto purge-only mode - container + bulk keep the stubs", () =>
{
    // container: vouched stub + unwatched regular (RequireWatched on) -> stub KEPT
    var data = Path.Combine(tmpRoot, "sr169h-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show Mix"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = Path.Combine(showDir, "S01E01.mkv"); WriteStub(e1.Path, "opMX1");
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000); // regular, NOT watched
    var children = new List<BaseItem> { e1, e2 };
    var env = MakeEnv(watched: false, item: season, data: data, cfg: c => c.RequireWatched = true, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    PutEntry(env.Reg, e1.Id.ToString(), e1.Path, "stubbed", "opMX1");
    var (a, al, pu, sk, fl, pp) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()), allowPurge: true);
    Check("SR169h container: stub KEPT, protected regular skipped, nothing purged", pu == 0 && al == 1 && a == 0 && sk.Any(s => s.Contains("E2") && s.Contains("not watched")), "pu=" + pu + " al=" + al + " a=" + a + " sk=" + string.Join("|", sk));
    Check("SR169h container: stub file + state intact", File.Exists(e1.Path) && StubFormat.Inspect(e1.Path).IsConfirmedStub && EntryState(env.Reg, e1.Path) == "stubbed");
    // bulk: [stub, unwatched regular] -> Refused vetoes purge-only -> KEPT line
    var data2 = Path.Combine(tmpRoot, "sr169h2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data2);
    var mvStub = MovieFile(Path.Combine(data2, "s.mkv"), "S"); WriteStub(mvStub.Path, "opMX2");
    var mvReg = MovieFile(BigFile(Path.Combine(data2, "r.mkv"), 400000), "R");
    var e2b = MakeEnv(watched: false, item: mvStub, data: data2, cfg: c => c.RequireWatched = true, libOverride: (m, a) =>
        m.Name == "GetItemList" ? (object)new List<BaseItem> { mvStub, mvReg }
        : m.Name == "GetVirtualFolders" ? (object)new List<MediaBrowser.Model.Entities.VirtualFolderInfo>
        { new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = Guid.Empty.ToString(), Name = "default", Locations = new[] { tmpRoot, data2 } } }
        : m.Name == "GetItemById" ? (a.Length > 0 && a[0] is Guid g ? (g == mvStub.Id ? mvStub : g == mvReg.Id ? mvReg : null) : null) : null);
    PutEntry(e2b.Reg, mvStub.Id.ToString(), mvStub.Path, "stubbed", "opMX2");
    var h = MakeHttpContext(e2b.Svc, "/Items", "DELETE", queryIds: mvStub.Id + "," + mvReg.Id, userId: e2b.User.Id);
    var res = RunBulk(e2b.Svc, h, new[] { mvStub.Id.ToString(), mvReg.Id.ToString() });
    Check("SR169h bulk: protected regular vetoes purge-only -> stub KEPT", BulkStatus(res) == 200 && BulkText(res).Contains("KEPT") && File.Exists(mvStub.Path) && EntryState(e2b.Reg, mvStub.Path) == "stubbed", BulkText(res));
});

Test("SR169i same-file dedupe inside an all-archived container is NOT a mixed selection - purges exactly once", () =>
{
    var data = Path.Combine(tmpRoot, "sr169i-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show Dup"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var pth = Path.Combine(showDir, "Shared.mkv"); WriteStub(pth, "opDP");
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.Path = pth;
    // 8.3 spelling of the SAME file: a different string, one file - the registry is path-
    // keyed on the RAW string, so only different spellings yield two vouched entries.
    if (!OperatingSystem.IsWindows()) { Check("SR169i skipped (8.3 short names are a Windows filesystem feature)", true); return; }
    var sb2 = new System.Text.StringBuilder(260);
    var shortRc = WinPaths.GetShortPathName(pth, sb2, (uint)sb2.Capacity);
    var shortPth = shortRc > 0 && shortRc < sb2.Capacity ? sb2.ToString() : pth;
    if (string.Equals(shortPth, pth, StringComparison.OrdinalIgnoreCase))
    { Check("SR169i skipped (8.3 names unavailable on this volume)", true); return; }
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id; e2.Path = shortPth;
    var children = new List<BaseItem> { e1, e2 };
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    PutEntry(env.Reg, e1.Id.ToString(), pth, "stubbed", "opDP");
    PutEntry(env.Reg, e2.Id.ToString(), shortPth, "stubbed", "opDP");
    var (a, al, pu, sk, fl, pp) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()), allowPurge: true);
    Check("SR169i purged exactly once, dedupe reported, never two actions on one file", pu == 1 && a == 0 && sk.Any(s => s.Contains("already handled")), "pu=" + pu + " sk=" + string.Join("|", sk));
    Check("SR169i file gone + purged entry tombstoned (dedupe-skipped entry untouched)",
        !File.Exists(pth) && env.Reg.FindByItem(e1.Id.ToString())?.State == "deleted"
        && env.Reg.FindByItem(e2.Id.ToString())?.State == "stubbed");
});

// ============ Sonarr identity & fail-closed regressions ============
// (1) Direct Sonarr restoration must work after Jellyfin drops the episode AND Sonarr drops
// its file record: the RECORDED identity (series boundary + SxxEyy numbers) stands in for the
// gone item - fail closed when the recorded numbers are missing or contradicted.
// (2) FreshSharedVerdict must distinguish a FAILED Sonarr lookup from a verified non-shared
// result: a swallowed exception never passes as successful verification (fail closed).

Test("SR170a Unarchive re-marks Sonarr after the Jellyfin item drops (no file record - recorded identity)", () =>
{
    var data = Path.Combine(tmpRoot, "sr170a-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show R5"); Directory.CreateDirectory(showDir);
    var pth = Path.Combine(showDir, "S01E01.mkv"); WriteStub(pth, "opSR1");
    var series = new FakeSeries { Id = Guid.NewGuid(), Name = "Show R5" };
    var seasonItem = new FakeSeason { Id = Guid.NewGuid(), ParentId = series.Id };
    var ep = new FakeEpisode { Id = Guid.NewGuid(), Name = "E1", ParentId = seasonItem.Id, IndexNumber = 1, ParentIndexNumber = 1, Path = pth };
    var reg = new StubRegistry(data);
    reg.Put(new StubEntry { ItemId = ep.Id.ToString(), Title = "Show R5 - S01E01", Path = pth, State = "stubbed", OpId = "opSR1", Kind = "episode", SeriesName = "Show R5", EpisodeText = "S01E01", SonarrSeriesId = 3, SonarrEpisodeIds = "11", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var gone = false;
    var folder = showDir.Replace('\\', '/');
    var puts = new List<string>();
    var env = MakeEnv(item: ep, data: data, reg: reg, cfg: c => { c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; },
        libOverride: (m, a) =>
        {
            if (m.Name == "GetVirtualFolders") return VFs(data);
            if (gone) return m.Name == "GetItemList" ? (object)new List<BaseItem>() : null; // the item is GONE
            if (m.Name == "GetItemList") return new List<BaseItem> { ep };
            if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == ep.Id ? (BaseItem)ep : g == seasonItem.Id ? seasonItem : g == series.Id ? series : null) : null;
            return null;
        });
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        if (m == "PUT") { puts.Add(q + " " + req.Content.ReadAsStringAsync().GetAwaiter().GetResult()); return ArrOk("{\"id\":11}"); }
        // Sonarr DROPPED the file record: no episodeFileId, no episodeFile object
        if (m == "GET" && q.StartsWith("/api/v3/episode/11")) return ArrOk("{\"id\":11,\"monitored\":true,\"seasonNumber\":1,\"episodeNumber\":1,\"series\":{\"id\":3,\"path\":\"" + folder + "\"}}");
        if (m == "POST") return ArrOk("{\"id\":1}");
        return ArrOk("[]");
    };
    var (ok1, m1) = env.Svc.UnstubItem(ep.Id.ToString(), true);
    Check("SR170a first Unarchive (item live) re-marks the episode via Sonarr", ok1 && puts.Count == 1 && (m1 ?? "").Contains("Sonarr re-marked"), m1);
    gone = true; // Jellyfin drops the library item
    var (ok2, m2) = env.Svc.UnstubItem(ep.Id.ToString(), true);
    Check("SR170a retry WITHOUT the item still re-marks via Sonarr (recorded series + S01E01 identity, no file record)",
        ok2 && puts.Count == 2 && (m2 ?? "").Contains("Sonarr re-marked") && !(m2 ?? "").Contains("no verified Sonarr match"), m2);
    Check("SR170a state awaiting-restoration throughout", EntryState(reg, pth) == "awaiting-restoration", EntryState(reg, pth) ?? "null");
});

Test("SR170b contradicted or unparseable recorded identity fails closed (item gone, no file record)", () =>
{
    var data = Path.Combine(tmpRoot, "sr170b-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show R5B"); Directory.CreateDirectory(showDir);
    var pth = Path.Combine(showDir, "S01E01.mkv");
    var reg = new StubRegistry(data);
    var id = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = id, Title = "Show R5B - S01E01", Path = pth, State = "deleted", OpId = "opSR2", Kind = "episode", SeriesName = "Show R5B", EpisodeText = "S01E01", SonarrSeriesId = 3, SonarrEpisodeIds = "11", StubbedAt = DateTime.UtcNow.AddHours(-2).ToString("o"), DeletedAt = DateTime.UtcNow.AddHours(-1).ToString("o") });
    reg.Save();
    var folder = showDir.Replace('\\', '/');
    var env = MakeEnv(data: data, reg: reg, cfg: c => { c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; },
        libOverride: (m, a) => m.Name == "GetVirtualFolders" ? (object)VFs(data) : null); // item never resolves: gone
    var puts = new List<string>();
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        if (m == "PUT") { puts.Add(q); return ArrOk("{\"id\":11}"); }
        // provider states episodeNumber 2; the entry recorded S01E01 -> contradiction
        if (m == "GET" && q.StartsWith("/api/v3/episode/11")) return ArrOk("{\"id\":11,\"monitored\":true,\"seasonNumber\":1,\"episodeNumber\":2,\"series\":{\"id\":3,\"path\":\"" + folder + "\"}}");
        return ArrOk("[]");
    };
    var (ok1, m1) = env.Svc.Reacquire(id);
    Check("SR170b provider numbers contradicting the recorded episode -> NOT accepted, state untouched",
        !ok1 && (m1 ?? "").Contains("NOT accepted") && puts.Count == 0 && reg.FindByItem(id).State == "deleted", m1);
    reg.Mutate(id, x => x.EpisodeText = "E01"); reg.Save(); // unparseable: no recorded numbers to stand in
    var (ok2, m2) = env.Svc.Reacquire(id);
    Check("SR170b unparseable recorded numbers -> fail closed (series membership alone never pins an episode)",
        !ok2 && (m2 ?? "").Contains("NOT accepted") && puts.Count == 0, m2);
});

Test("SR170c tombstone Reacquire succeeds after the item drops (recorded identity, no file record)", () =>
{
    var data = Path.Combine(tmpRoot, "sr170c-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show R5C"); Directory.CreateDirectory(showDir);
    var pth = Path.Combine(showDir, "S01E01.mkv");
    var reg = new StubRegistry(data);
    var id = Guid.NewGuid().ToString();
    reg.Put(new StubEntry { ItemId = id, Title = "Show R5C - S01E01", Path = pth, State = "deleted", OpId = "opSR3", Kind = "episode", SeriesName = "Show R5C", EpisodeText = "S01E01", SonarrSeriesId = 3, SonarrEpisodeIds = "11", StubbedAt = DateTime.UtcNow.AddHours(-2).ToString("o"), DeletedAt = DateTime.UtcNow.AddHours(-1).ToString("o") });
    reg.Save();
    var folder = showDir.Replace('\\', '/');
    var env = MakeEnv(data: data, reg: reg, cfg: c => { c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; },
        libOverride: (m, a) => m.Name == "GetVirtualFolders" ? (object)VFs(data) : null);
    var puts = new List<string>();
    env.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        if (m == "PUT") { puts.Add(q); return ArrOk("{\"id\":11}"); }
        if (m == "GET" && q.StartsWith("/api/v3/episode/11")) return ArrOk("{\"id\":11,\"monitored\":false,\"seasonNumber\":1,\"episodeNumber\":1,\"series\":{\"id\":3,\"path\":\"" + folder + "\"}}"); // NO file record
        if (m == "POST") return ArrOk("{\"id\":1}");
        return ArrOk("[]");
    };
    var (ok, msg) = env.Svc.Reacquire(id);
    Check("SR170c item gone + no Sonarr file record -> direct re-request ACCEPTED (recorded identity)",
        ok && (msg ?? "").Contains("accepted") && puts.Any(p => p.StartsWith("/api/v3/episode/11")), msg + " " + string.Join("|", puts));
    Check("SR170c state committed re-requested", reg.FindByItem(id).State == "re-requested", reg.FindByItem(id)?.State ?? "null");
});

Test("SR170d a FAILED Sonarr lookup is never a verified non-shared verdict (fail closed; reachable clean = proceed)", () =>
{
    var tvJson = "{\"title\":\"Show R5D\",\"mediaStatus\":5,\"requests\":[],\"seasons\":[{\"seasonNumber\":1,\"status\":5}]}";
    // FAILED lookup: Sonarr answers 500 -> verdict UNKNOWN -> Seerr refuses, stub stays
    var (env, ep, reg, pth) = SeerrEpEnv(Path.Combine(tmpRoot, "sr170d1-" + Guid.NewGuid().ToString("N")), "Show R5D", "5101", 1, "opSR4", extra: c => { c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; });
    var bodies = new List<string>(); var posts = new List<string>();
    SeerrEpFactory(env.Svc, tvJson, SeerrCreated, posts, bodies);
    env.Svc.Sender = req => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError);
    var (ok, msg) = env.Svc.RequestRestorationOnPlayback(ep, env.User.Id);
    Check("SR170d Sonarr lookup failed -> verdict unknown, Seerr refuses (stub stays, no request)",
        !ok && posts.Count == 0 && File.Exists(pth) && StubFormat.Inspect(pth).IsConfirmedStub && (msg ?? "").Contains("could not be verified"), msg);
    Check("SR170d state still stubbed", EntryState(reg, pth) == "stubbed", EntryState(reg, pth) ?? "null");
    // CONTROL: Sonarr reachable and clean (episode file sits on ANOTHER path -> direct fails,
    // verdict probes succeed) -> the Seerr season request goes out as before
    var (env2, ep2, reg2, pth2) = SeerrEpEnv(Path.Combine(tmpRoot, "sr170d2-" + Guid.NewGuid().ToString("N")), "Show R5E", "5102", 1, "opSR5", extra: c => { c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; });
    var folder2 = Path.GetDirectoryName(pth2).Replace('\\', '/');
    var bodies2 = new List<string>(); var posts2 = new List<string>();
    SeerrEpFactory(env2.Svc, tvJson.Replace("Show R5D", "Show R5E"), SeerrCreated, posts2, bodies2);
    env2.Svc.Sender = req =>
    {
        var m = req.Method.ToString(); var q = req.RequestUri.PathAndQuery;
        if (m == "GET" && q == "/api/v3/series") return ArrOk("[{\"id\":3,\"path\":\"" + folder2 + "\"}]");
        if (m == "GET" && q.StartsWith("/api/v3/episode?")) return ArrOk("[{\"id\":11,\"seasonNumber\":1,\"episodeNumber\":1,\"episodeFileId\":22}]");
        if (m == "GET" && q.StartsWith("/api/v3/episodefile/22")) return ArrOk("{\"id\":22,\"path\":\"" + folder2 + "/Other.mkv\"}"); // NOT the recorded file -> direct fails
        return ArrOk("[]");
    };
    var (ok2, msg2) = env2.Svc.RequestRestorationOnPlayback(ep2, env2.User.Id);
    var jo = bodies2.Count == 1 ? Newtonsoft.Json.Linq.JObject.Parse(bodies2[0]) : null;
    Check("SR170d Sonarr reachable + clean (not shared) -> Seerr proceeds (season 1)",
        ok2 && posts2.Count == 1 && jo != null && (int)jo["mediaId"] == 5102 && (int)jo["seasons"][0] == 1, msg2 + " " + string.Join("|", bodies2));
});

// ================= platform & public-surface compatibility =================

Test("H17 settings page API base survives reverse-proxy base paths", () =>
{
    string html = FindConfigPage();
    Check("H17 page found", html != null);
    Check("H17 no bare origin+root API", html != null && !html.Contains("var API = location.origin + '/';"));
    Check("H17 anchors on the web app /web/ segment", html != null && html.Contains("indexOf('/web/')"));
    Check("H17 prefix-aware base + origin fallback", html != null && html.Contains("location.origin + p.substring(0, i) + '/'") && html.Contains("return location.origin + '/';"));
    // Live check on a fresh 12.4: the 12.x web client stores per-server credentials in
    // jellyfin_credentials (no jellyfin-token key), so the token lookup must read both.
    Check("H17 token: legacy jellyfin-token kept", html != null && html.Contains("jellyfin-token"));
    Check("H17 token: jellyfin_credentials per-server lookup", html != null && html.Contains("jellyfin_credentials") && html.Contains("AccessToken") && html.Contains("location.origin.indexOf(s.LocalAddress) === 0"));
});

Test("CP1 registry/journal folder resolves into the persistent Jellyfin data dir", () =>
{
    var tmp = Path.Combine(Path.GetTempPath(), "aod-cp1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tmp);
    var paths = (MediaBrowser.Common.Configuration.IApplicationPaths)MakeProxy(typeof(MediaBrowser.Common.Configuration.IApplicationPaths), (m, a) => m.Name == "get_PluginsPath" ? tmp : null);
    var f1 = PluginServiceRegistrator.ResolveDataFolder(paths);
    Check("CP1 target = plugins path + plugin namespace", f1.Contains("Jellyfin.Plugin.ArchiveOnDelete"), f1);
    var legacy = Path.Combine(AppContext.BaseDirectory, "stubber-data");
    var orphan = Path.Combine(AppContext.BaseDirectory, "archive-on-delete-data");
    Directory.CreateDirectory(legacy);
    File.WriteAllText(Path.Combine(legacy, "registry.json"), "[{\"ItemId\":\"legacy\"}]");
    var f2 = PluginServiceRegistrator.ResolveDataFolder(paths);
    Check("CP1 legacy registry migrated into the data dir", File.Exists(Path.Combine(f2, "registry.json")));
    Check("CP1 legacy source kept (rollback safety)", File.Exists(Path.Combine(legacy, "registry.json")));
    File.WriteAllText(Path.Combine(f2, "registry.json"), "[{\"ItemId\":\"persistent\"}]");
    var f3 = PluginServiceRegistrator.ResolveDataFolder(paths);
    Check("CP1 populated data dir wins over legacy", File.ReadAllText(Path.Combine(f3, "registry.json")).Contains("persistent"));
    var f4 = PluginServiceRegistrator.ResolveDataFolder(null);
    Check("CP1 host-less fallback keeps the old install-dir location", (AppContext.BaseDirectory ?? "").Length > 0 && f4.StartsWith(AppContext.BaseDirectory), f4);
    try { Directory.Delete(tmp, true); } catch { }
    try { Directory.Delete(legacy, true); } catch { }
    try { Directory.Delete(orphan, true); } catch { }
});

Test("CP1b legacy migration (registry + journal + artwork) is atomic and restart-safe", () =>
{
    var tmp = Path.Combine(Path.GetTempPath(), "aod-cp1b-" + Guid.NewGuid().ToString("N"));
    var paths = (MediaBrowser.Common.Configuration.IApplicationPaths)MakeProxy(typeof(MediaBrowser.Common.Configuration.IApplicationPaths), (m, a) => m.Name == "get_PluginsPath" ? tmp : null);
    var legacy = Path.Combine(AppContext.BaseDirectory, "stubber-data");
    // an older install: registry + journal + badge artwork stash (images/<id>/*.orig)
    Directory.CreateDirectory(Path.Combine(legacy, "images", "item7"));
    File.WriteAllText(Path.Combine(legacy, "registry.json"), "[{\"ItemId\":\"legacy\"}]");
    File.WriteAllText(Path.Combine(legacy, "journal.json"), "[{\"op\":\"legacy\"}]");
    File.WriteAllText(Path.Combine(legacy, "images", "item7", "Primary.orig"), "artwork-bytes");
    var f = PluginServiceRegistrator.ResolveDataFolder(paths);
    var target = Path.Combine(tmp, "Jellyfin.Plugin.ArchiveOnDelete");
    Check("CP1b registry+journal+artwork all migrated", File.ReadAllText(Path.Combine(target, "registry.json")).Contains("legacy")
        && File.ReadAllText(Path.Combine(target, "journal.json")).Contains("legacy")
        && File.ReadAllText(Path.Combine(target, "images", "item7", "Primary.orig")) == "artwork-bytes");
    Check("CP1b completion marker written, sources kept", File.Exists(Path.Combine(target, PluginServiceRegistrator.MigrationMarker))
        && File.Exists(Path.Combine(legacy, "registry.json")) && File.Exists(Path.Combine(legacy, "images", "item7", "Primary.orig")));
    Check("CP1b no .migrating temp files after a clean pass", Directory.GetFiles(target, "*.migrating", SearchOption.AllDirectories).Length == 0);
    // marker short-circuits: legacy changes afterwards must NOT be re-copied
    File.WriteAllText(Path.Combine(legacy, "registry.json"), "[{\"ItemId\":\"CHANGED-AFTER-MIGRATION\"}]");
    var f2 = PluginServiceRegistrator.ResolveDataFolder(paths);
    Check("CP1b completed migration never re-runs", f2 == target && !File.ReadAllText(Path.Combine(target, "registry.json")).Contains("CHANGED"));
    // interrupted pass (crash between copy and move): orphan temp dropped, missing files resume
    var tmp2 = Path.Combine(Path.GetTempPath(), "aod-cp1b2-" + Guid.NewGuid().ToString("N"));
    var paths2 = (MediaBrowser.Common.Configuration.IApplicationPaths)MakeProxy(typeof(MediaBrowser.Common.Configuration.IApplicationPaths), (m, a) => m.Name == "get_PluginsPath" ? tmp2 : null);
    var target2 = Path.Combine(tmp2, "Jellyfin.Plugin.ArchiveOnDelete");
    Directory.CreateDirectory(target2);
    File.WriteAllText(Path.Combine(target2, "journal.json"), "[{\"op\":\"legacy\"}]"); // half-migrated: journal landed, registry never did
    File.WriteAllText(Path.Combine(target2, "registry.json.migrating"), "GARBAGE-HALF-COPY");
    var f3 = PluginServiceRegistrator.ResolveDataFolder(paths2);
    Check("CP1b interrupted pass resumes: registry lands, journal untouched, marker written",
        f3 == target2 && File.ReadAllText(Path.Combine(target2, "registry.json")).Contains("CHANGED-AFTER-MIGRATION")
        && File.ReadAllText(Path.Combine(target2, "journal.json")) == "[{\"op\":\"legacy\"}]"
        && File.Exists(Path.Combine(target2, PluginServiceRegistrator.MigrationMarker)));
    Check("CP1b orphan .migrating cleaned, nothing half-written left", !File.Exists(Path.Combine(target2, "registry.json.migrating"))
        && Directory.GetFiles(target2, "*.migrating", SearchOption.AllDirectories).Length == 0);
    try { Directory.Delete(tmp, true); } catch { }
    try { Directory.Delete(tmp2, true); } catch { }
    try { Directory.Delete(legacy, true); } catch { }
});

Test("Migration merges BOTH legacy folders; a pre-populated target records the completed pass", () =>
{
    var tmp = Path.Combine(Path.GetTempPath(), "aod-cp1c-" + Guid.NewGuid().ToString("N"));
    var paths = (MediaBrowser.Common.Configuration.IApplicationPaths)MakeProxy(typeof(MediaBrowser.Common.Configuration.IApplicationPaths), (m, a) => m.Name == "get_PluginsPath" ? tmp : null);
    var legacy1 = Path.Combine(AppContext.BaseDirectory, "stubber-data");
    var legacy2 = Path.Combine(AppContext.BaseDirectory, "archive-on-delete-data");
    Directory.CreateDirectory(legacy1); Directory.CreateDirectory(legacy2);
    File.WriteAllText(Path.Combine(legacy1, "registry.json"), "[{\"ItemId\":\"L1\"}]");
    File.WriteAllText(Path.Combine(legacy2, "journal.json"), "[{\"OpId\":\"L2\"}]");
    Directory.CreateDirectory(Path.Combine(legacy2, "images"));
    File.WriteAllText(Path.Combine(legacy2, "images", "art.orig"), "bytes2");
    var target = Path.Combine(tmp, "Jellyfin.Plugin.ArchiveOnDelete");
    var f = PluginServiceRegistrator.ResolveDataFolder(paths);
    Check("both legacy folders merge into the target (registry + journal + artwork)", f == target
        && File.ReadAllText(Path.Combine(target, "registry.json")).Contains("L1")
        && File.ReadAllText(Path.Combine(target, "journal.json")).Contains("L2")
        && File.ReadAllText(Path.Combine(target, "images", "art.orig")) == "bytes2"
        && File.Exists(Path.Combine(target, PluginServiceRegistrator.MigrationMarker)));
    // pre-populated target (real data, no marker): the pass is recorded, legacy folders stay stale/untouched
    var tmp2 = Path.Combine(Path.GetTempPath(), "aod-cp1c2-" + Guid.NewGuid().ToString("N"));
    var paths2 = (MediaBrowser.Common.Configuration.IApplicationPaths)MakeProxy(typeof(MediaBrowser.Common.Configuration.IApplicationPaths), (m, a) => m.Name == "get_PluginsPath" ? tmp2 : null);
    var target2 = Path.Combine(tmp2, "Jellyfin.Plugin.ArchiveOnDelete");
    Directory.CreateDirectory(target2);
    File.WriteAllText(Path.Combine(target2, "registry.json"), "[{\"ItemId\":\"REAL\"}]");
    File.WriteAllText(Path.Combine(legacy1, "registry.json"), "[{\"ItemId\":\"STALE-L1\"}]");
    File.WriteAllText(Path.Combine(legacy2, "stale.txt"), "stale");
    var f2 = PluginServiceRegistrator.ResolveDataFolder(paths2);
    Check("pre-populated target wins AND the completed pass is recorded", f2 == target2
        && File.ReadAllText(Path.Combine(target2, "registry.json")).Contains("REAL")
        && !File.Exists(Path.Combine(target2, "stale.txt"))
        && File.Exists(Path.Combine(target2, PluginServiceRegistrator.MigrationMarker)));
    try { Directory.Delete(tmp, true); } catch { }
    try { Directory.Delete(tmp2, true); } catch { }
    try { Directory.Delete(legacy1, true); } catch { }
    try { Directory.Delete(legacy2, true); } catch { }
});

Test("CP2 path comparisons follow the operating system", () =>
{
    var win = OperatingSystem.IsWindows();
    Check("CP2 comparer matches OS", (StubRegistry.PathCmp == StringComparison.OrdinalIgnoreCase) == win);
    var dir = Path.Combine(Path.GetTempPath(), "aod-cp2-" + Guid.NewGuid().ToString("N"));
    var reg = new StubRegistry(dir);
    var p1 = win ? "M:\\Movies\\A.MKV" : "/movies/A.MKV";
    var p2 = win ? "m:\\movies\\a.mkv" : "/movies/a.mkv";
    reg.Put(new StubEntry { ItemId = Guid.NewGuid().ToString(), Path = p1, State = "stubbed" });
    var hit = reg.FindByPath(p2);
    Check("CP2 case-differing path resolves the same file on Windows", !win || hit != null);
    Check("CP2 case-differing paths stay distinct on Linux", win || hit == null);
    Check("CP2 per-path lock follows OS semantics", (StubRegistry.PathLock(p1) == StubRegistry.PathLock(p2)) == win);
    try { Directory.Delete(dir, true); } catch { }
});

Test("CP6 real case-differing FILES stay distinct on a case-sensitive filesystem (merge on Windows)", () =>
{
    var win = OperatingSystem.IsWindows();
    var dir = Path.Combine(Path.GetTempPath(), "aod-cp6-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var upper = Path.Combine(dir, "A.MKV");
    var lower = Path.Combine(dir, "a.mkv");
    File.WriteAllBytes(upper, new byte[] { 1 });
    File.WriteAllBytes(lower, new byte[] { 2 });
    var realCount = Directory.GetFiles(dir).Length;
    Check("CP6 host filesystem behaves per OS", win ? realCount == 1 : realCount == 2, "files=" + realCount);
    var reg = new StubRegistry(dir);
    reg.Put(new StubEntry { ItemId = "up", Path = upper, State = "stubbed" });
    if (win)
    {
        Check("CP6 Windows treats case-variants as the same file (ignore-case semantics)", string.Equals(upper, lower, StringComparison.OrdinalIgnoreCase));
    }
    else
    {
        // the real POSIX filesystem (ubuntu CI runner, Linux installs) is case-SENSITIVE
        reg.Put(new StubEntry { ItemId = "low", Path = lower, State = "stubbed" });
        Check("CP6 FindByPath resolves each case-variant to its OWN entry", reg.FindByPath(upper) != null && reg.FindByPath(upper).ItemId == "up" && reg.FindByPath(lower) != null && reg.FindByPath(lower).ItemId == "low");
        Check("CP6 per-path locks differ for case-variants", StubRegistry.PathLock(upper) != StubRegistry.PathLock(lower));
        reg.RemoveForPath(lower);
        Check("CP6 removing one variant leaves the other intact", reg.FindByPath(upper) != null && reg.FindByPath(upper).ItemId == "up" && reg.FindByPath(lower) == null);
    }
    try { Directory.Delete(dir, true); } catch { }
});

Test("CP7 unwritable data dir fails HONESTLY (real POSIX permissions; CI runners are non-root)", () =>
{
    if (OperatingSystem.IsWindows())
    {
        // POSIX chmod is not the Windows permission model; the save-failure contract is
        // covered on every OS by the FailAfterSave seam (D5b honest failure).
        Check("CP7 skipped on Windows (POSIX permission model)", true);
        return;
    }
    var dir = Path.Combine(Path.GetTempPath(), "aod-cp7-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var reg = new StubRegistry(dir);
    reg.Put(new StubEntry { ItemId = "x", Path = Path.Combine(dir, "m.mkv"), State = "stubbed" });
    // the Docker/container reality: a non-root user (PUID/PGID) without write access to the volume
    File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute); // chmod(2) on the dir
    try
    {
        Check("CP7 Save() into a read-only dir returns false (never a silent success)", !reg.Save());
        Check("CP7 in-memory state untouched by the failed save", reg.FindByPath(Path.Combine(dir, "m.mkv")) != null && reg.FindByPath(Path.Combine(dir, "m.mkv")).ItemId == "x");
    }
    finally
    {
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
    // migration fallback: unwritable TARGET + legacy registry -> stay on the legacy folder, never blind
    var tmp = Path.Combine(Path.GetTempPath(), "aod-cp7b-" + Guid.NewGuid().ToString("N"));
    var target = Path.Combine(tmp, "Jellyfin.Plugin.ArchiveOnDelete");
    Directory.CreateDirectory(target);
    File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    var legacy = Path.Combine(AppContext.BaseDirectory, "stubber-data");
    Directory.CreateDirectory(legacy);
    File.WriteAllText(Path.Combine(legacy, "registry.json"), "[{\"ItemId\":\"legacy\"}]");
    var paths = (MediaBrowser.Common.Configuration.IApplicationPaths)MakeProxy(typeof(MediaBrowser.Common.Configuration.IApplicationPaths), (m, a) => m.Name == "get_PluginsPath" ? tmp : null);
    var f = PluginServiceRegistrator.ResolveDataFolder(paths);
    Check("CP7 unwritable target falls back to the legacy folder (never blind)", f == legacy, f);
    Check("CP7 legacy source untouched by the failed migration", File.Exists(Path.Combine(legacy, "registry.json")));
    File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    try { Directory.Delete(tmp, true); } catch { }
    try { Directory.Delete(legacy, true); } catch { }
});

Test("CP4/CP5 Moonfin hints host-derived, build scripts free of machine defaults", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "aod-cp4-" + Guid.NewGuid().ToString("N"));
    var reg = new StubRegistry(dir);
    var paths = (MediaBrowser.Common.Configuration.IApplicationPaths)MakeProxy(typeof(MediaBrowser.Common.Configuration.IApplicationPaths), (m, a) =>
        m.Name == "get_PluginConfigurationsPath" ? "/cfg" : (m.Name == "get_DataPath" ? "/data" : null));
    StubService SvcWith(MediaBrowser.Common.Configuration.IApplicationPaths p) => new StubService(
        (ILibraryManager)MakeProxy(typeof(ILibraryManager), (m, a) => null),
        (IUserDataManager)MakeProxy(typeof(IUserDataManager), (m, a) => null),
        (IUserManager)MakeProxy(typeof(IUserManager), (m, a) => null),
        reg,
        (ISessionManager)MakeProxy(typeof(ISessionManager), (m, a) => null),
        LoggerFor<StubService>(),
        p);
    var cands = SvcWith(paths).MoonfinHintCandidates();
    Check("CP4 Jellyfin plugin configurations dir first", cands.Count >= 2 && cands[0] == Path.Combine("/cfg", "Moonfin.Server.xml"), string.Join(" | ", cands));
    Check("CP4 data-dir candidate second", cands.Count >= 2 && cands[1] == Path.Combine("/data", "configurations", "Moonfin.Server.xml"));
    var cands2 = SvcWith(null).MoonfinHintCandidates();
    Check("CP4 host-less: install-dir candidates only", cands2.Count == 2 && cands2[0].StartsWith(AppContext.BaseDirectory ?? ""), string.Join(" | ", cands2));
    var d = AppContext.BaseDirectory; var root = d;
    for (var i = 0; i < 6 && d != null; i++) { if (Directory.Exists(Path.Combine(d, "Configuration"))) { root = d; break; } d = Path.GetDirectoryName(d); }
    var bad = Directory.GetFiles(root, "*.cs", SearchOption.TopDirectoryOnly).Where(f => File.ReadAllText(f).Contains(@"C:\ProgramData")).ToList();
    Check("CP5 no C:\\ProgramData literal in runtime sources", bad.Count == 0, string.Join(", ", bad));
    var csproj = File.ReadAllText(Path.Combine(root, "ArchiveOnDelete.csproj"));
    Check("CP5 csproj has no machine-specific default JfDir", !csproj.Contains(@"C:\Program Files\Jellyfin"));
    Check("CP5 csproj defaults to the official NuGet packages", csproj.Contains("PackageReference Include=\"Jellyfin.Controller\""));
    var buildPs1 = File.ReadAllText(Path.Combine(root, "build.ps1"));
    Check("CP5 build.ps1 carries no machine-specific defaults", !buildPs1.Contains(@"C:\ProgramData") && !buildPs1.Contains(@"C:\Program Files\Jellyfin") && buildPs1.Contains("JF_PLUGINS"));
    try { Directory.Delete(dir, true); } catch { }
});

// ================= badge gating, honest notices, batch caches =================

string PngArt(string path)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path));
    using var bmp = new SkiaSharp.SKBitmap(320, 180);
    using var canvas = new SkiaSharp.SKCanvas(bmp);
    canvas.Clear(SkiaSharp.SKColors.DarkSlateGray);
    using var img = SkiaSharp.SKImage.FromBitmap(bmp);
    using var d = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
    File.WriteAllBytes(path, d.ToArray());
    return path;
}
void ClearBadgeThrottle(StubService svc, string itemId)
{
    var f = typeof(StubService).GetField("_badgeLastApply", BindingFlags.NonPublic | BindingFlags.Instance);
    ((System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)f.GetValue(svc)).TryRemove(itemId, out _);
}
object InvokePriv(object target, string name, params object[] args)
{
    // Walk the hierarchy: GetMethod on a derived type does not surface private methods
    // declared by a base (DL3 calls ApplyMarkers on a derived test service).
    for (var t = target.GetType(); t != null; t = t.BaseType)
    {
        var mi = t.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        if (mi != null) return mi.Invoke(target, args);
    }
    throw new MissingMethodException(target.GetType().FullName ?? "?", name);
}
List<MediaBrowser.Model.Entities.VirtualFolderInfo> VFs(string data) => new()
{ new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = Guid.Empty.ToString(), Name = "default", Locations = new[] { tmpRoot, data } } };

Test("AC1 BadgeEnabled off: no badge at the archive entry point and on refresh events", () =>
{
    var data = Path.Combine(tmpRoot, "ac1-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth, "AC1");
    var art = PngArt(Path.Combine(data, "art.png"));
    item.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = art, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    EventHandler<ItemChangeEventArgs> captured = null;
    var env = MakeEnv(item: item, data: data, cfg: c => c.BadgeEnabled = false, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { captured = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return new List<BaseItem> { item };
        if (m.Name == "GetItemById") return a[0] is Guid g && g == item.Id ? item : null;
        return null;
    });
    Check("AC1 archived with badge off", env.Svc.StubItemCore(item).ok);
    Check("AC1 artwork NOT repointed", item.ImageInfos[0].Path == art, item.ImageInfos[0].Path);
    Check("AC1 no badge file", !StubBadge.IsBadgePath(data, item.ImageInfos[0].Path));
    captured?.Invoke(null, new ItemChangeEventArgs { Item = item });
    Check("AC1 refresh event with badge off: artwork untouched", item.ImageInfos[0].Path == art, item.ImageInfos[0].Path);
});

Test("AC2 stale events never re-badge a restored item; the badge gate revalidates under the lock", () =>
{
    var data = Path.Combine(tmpRoot, "ac2-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth, "AC2");
    var art = PngArt(Path.Combine(data, "art.png"));
    item.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = art, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    EventHandler<ItemChangeEventArgs> captured = null;
    var env = MakeEnv(item: item, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { captured = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return new List<BaseItem> { item };
        if (m.Name == "GetItemById") return a[0] is Guid g && g == item.Id ? item : null;
        return null;
    });
    Check("AC2 archived + badged", env.Svc.StubItemCore(item).ok && StubBadge.IsBadgePath(data, item.ImageInfos[0].Path), item.ImageInfos[0].Path);
    // verified restore: placeholder removed, real file back, restore confirmed + stripped
    env.Svc.UnstubItem(item.Id.ToString(), false);
    File.WriteAllBytes(pth, new byte[400000]);
    var (okR, msgR) = env.Svc.UnstubItem(item.Id.ToString(), false);
    Check("AC2 restored + badge stripped", okR && item.ImageInfos[0].Path == art, msgR + " " + item.ImageInfos[0].Path);
    // stale event aimed at the restored item (throttle cleared so ONLY the gate can stop it)
    ClearBadgeThrottle(env.Svc, item.Id.ToString());
    captured?.Invoke(null, new ItemChangeEventArgs { Item = item });
    Check("AC2 stale event does not re-badge", item.ImageInfos[0].Path == art, item.ImageInfos[0].Path);
    // the gate itself revalidates: invoked directly on a restored entry, no badge
    InvokePriv(env.Svc, "ApplyBadgeGated", item, false);
    Check("AC2 ApplyBadgeGated refuses a restored entry", item.ImageInfos[0].Path == art, item.ImageInfos[0].Path);
    // re-archive race: the same item archived AGAIN is a fresh cycle - the badge returns
    var (ok2, m2) = env.Svc.StubItemCore(item);
    Check("AC2 re-archived", ok2, m2);
    Check("AC2 fresh badge on the re-archive", StubBadge.IsBadgePath(data, item.ImageInfos[0].Path) && item.ImageInfos[0].Path != art, item.ImageInfos[0].Path);
});

Test("AC3 stale strip never touches an active archive; a restored entry still strips", () =>
{
    var data = Path.Combine(tmpRoot, "ac3-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth, "AC3");
    var art = PngArt(Path.Combine(data, "art.png"));
    item.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = art, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    var env = MakeEnv(item: item, data: data);
    Check("AC3 archived + badged", env.Svc.StubItemCore(item).ok && StubBadge.IsBadgePath(data, item.ImageInfos[0].Path));
    var markedName = item.Name;
    env.Reg.Mutate(item.Id.ToString(), x => x.MarkersPending = true); // a stale pending flag from an old cycle
    var stripped = (bool)InvokePriv(env.Svc, "StripMarkers", item, false);
    Check("AC3 strip refused while the entry is stubbed", !stripped && item.Name == markedName, item.Name);
    Check("AC3 badge untouched while stubbed", StubBadge.IsBadgePath(data, item.ImageInfos[0].Path), item.ImageInfos[0].Path);
    Check("AC3 markers intact while stubbed", item.Overview.StartsWith(StubService.OverviewNotice), item.Overview);
    // control: a genuinely restored entry still strips
    env.Reg.Mutate(item.Id.ToString(), x => x.State = "awaiting-restoration");
    var stripped2 = (bool)InvokePriv(env.Svc, "StripMarkers", item, false);
    Check("AC3 strip runs for awaiting-restoration", stripped2 && !item.Name.EndsWith(" [Archived]"), item.Name);
});

Test("AC4 manifest write failure: artwork NOT repointed, no temp litter (atomic-before-repoint)", () =>
{
    var data = Path.Combine(tmpRoot, "ac4-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth, "AC4");
    var art = PngArt(Path.Combine(data, "art.png"));
    item.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = art, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    // occupy the manifest path with a directory: the atomic Move over it MUST fail
    Directory.CreateDirectory(StubBadge.ManifestPath(data, item.Id.ToString()));
    var env = MakeEnv(item: item, data: data);
    Check("AC4 archive stays best-effort ok", env.Svc.StubItemCore(item).ok);
    Check("AC4 artwork NOT repointed without a committed manifest", item.ImageInfos[0].Path == art, item.ImageInfos[0].Path);
    var folder = StubBadge.ImagesFolder(data, item.Id.ToString());
    var litter = Directory.GetFiles(folder, "*.tmp-*", SearchOption.AllDirectories);
    Check("AC4 no temp litter after the failed write", litter.Length == 0, string.Join(",", litter));
    // control: once the manifest path is free, the same entry stamps normally
    Directory.Delete(StubBadge.ManifestPath(data, item.Id.ToString()));
    ClearBadgeThrottle(env.Svc, item.Id.ToString());
    InvokePriv(env.Svc, "ApplyBadgeGated", item, false);
    Check("AC4 control: manifest + repoint once writable", StubBadge.IsBadgePath(data, item.ImageInfos[0].Path) && File.Exists(StubBadge.ManifestPath(data, item.Id.ToString())), item.ImageInfos[0].Path);
});

Test("AC5 restore sentence is flag-only: fixed text regardless of provider config, stored identity or shared files (no probe under the gate)", () =>
{
    string Sentence(bool movie, Action<PluginConfiguration> cfg, Action<StubEntry> seed)
    {
        var data = Path.Combine(tmpRoot, "ac5-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data);
        var reg = new StubRegistry(data);
        var ipath = Path.Combine(data, movie ? "m.mkv" : "e.mkv");
        WriteStub(ipath, "opAC5"); // a confirmed stub: Reconcile keeps the entry "stubbed"
        BaseItem it = movie
            ? MovieFile(ipath, "AC5")
            : new FakeEpisode { Id = Guid.NewGuid(), Name = "AC5E", Path = ipath, ParentIndexNumber = 1, IndexNumber = 2 };
        reg.Put(new StubEntry { ItemId = it.Id.ToString(), Title = it.Name, Path = it.Path, State = "stubbed", OpId = "opAC5", Kind = movie ? "movie" : "episode", StubbedAt = DateTime.UtcNow.ToString("o") });
        reg.Save();
        if (seed != null) reg.Mutate(it.Id.ToString(), seed); // FindByItem hands out a SHALLOW COPY - seed through Mutate
        EventHandler<ItemChangeEventArgs> captured = null;
        var env = MakeEnv(item: it, data: data, reg: reg,
            // the sentence tests the FLAG mechanism: default it on BEFORE the caller's
            // cfg so an explicit false (the AC5 off-case) still wins
            cfg: c => { c.RestoreOnPlayback = true; cfg?.Invoke(c); }, libOverride: (m, a) =>
        {
            if (m.Name == "add_ItemUpdated") { captured = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
            if (m.Name == "GetVirtualFolders") return VFs(data);
            if (m.Name == "GetItemList") return new List<BaseItem> { it };
            if (m.Name == "GetItemById") return a[0] is Guid g && g == it.Id ? it : null;
            return null;
        });
        it.Overview = "user text";
        it.Name = "plain";
        captured?.Invoke(null, new ItemChangeEventArgs { Item = it });
        return it.Overview;
    }
    var radarr = (Action<PluginConfiguration>)(c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    var sonarr = (Action<PluginConfiguration>)(c => { c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; });
    var want = StubService.OverviewNotice + StubService.PlayRestoreNotice + "\n\nuser text";
    var bare = StubService.OverviewNotice + "\n\nuser text";
    Check("AC5 stored Radarr id WITHOUT Radarr config: fixed sentence anyway", Sentence(true, null, x => x.RadarrMovieId = 42) == want);
    Check("AC5 stored Radarr id WITH Radarr config: same fixed sentence", Sentence(true, radarr, x => x.RadarrMovieId = 42) == want);
    Check("AC5 stored Sonarr identity WITHOUT Sonarr config: same fixed sentence", Sentence(false, null, x => { x.SonarrSeriesId = 7; x.SonarrEpisodeIds = "11"; }) == want);
    Check("AC5 stored Sonarr identity WITH Sonarr config: same fixed sentence", Sentence(false, sonarr, x => { x.SonarrSeriesId = 7; x.SonarrEpisodeIds = "11"; }) == want);
    Check("AC5 shared Sonarr file: same fixed sentence (the refusal is a play-time gate)", Sentence(false, sonarr, x => { x.SonarrSeriesId = 7; x.SonarrEpisodeIds = "11"; x.SonarrSharedFile = true; }) == want);
    Check("AC5 Seerr enabled but URL unconfigured: same fixed sentence", Sentence(true, c => { c.SeerrEnabled = true; c.SeerrApiKey = "sk"; }, x => x.SeerrTmdbId = "123") == want);
    Check("AC5 Seerr fully configured: same fixed sentence", Sentence(true, c => { c.SeerrEnabled = true; c.SeerrUrl = "http://seerr.test"; c.SeerrApiKey = "sk"; }, x => x.SeerrTmdbId = "123") == want);
    Check("AC5 playback setting off: sentence omitted, description intact", Sentence(true, c => c.RestoreOnPlayback = false, null) == bare);
    // probe-free gate: the unconfigured-URL case must NOT block on a connectivity probe
    var sw = System.Diagnostics.Stopwatch.StartNew();
    Sentence(true, c => { c.SeerrEnabled = true; c.SeerrApiKey = "sk"; }, x => x.SeerrTmdbId = "123");
    sw.Stop();
    Check("AC5 notice gate never blocks on a provider probe", sw.ElapsedMilliseconds < 2500, sw.ElapsedMilliseconds + "ms");
});

Test("AC6 Seerr archive-time advisory runs ONLY when the restore promise depends on Seerr", () =>
{
    // Radarr link present: the promise rides on Radarr - no Seerr advisory call at all
    var data = Path.Combine(tmpRoot, "ac6a-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "Movie", "movie.mkv"), 400000);
    var mv = MovieFile(pth, "AC6a");
    var env = MakeEnv(item: mv, data: data, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.SeerrEnabled = true; c.SeerrUrl = "http://seerr.test"; c.SeerrApiKey = "sk"; });
    var fwd = pth.Replace('\\', '/');
    env.Svc.Sender = req =>
    {
        var q = req.RequestUri.PathAndQuery; var m = req.Method.ToString();
        if (m == "GET" && q == "/api/v3/movie") return ArrOk("[{\"id\":5,\"path\":\"C:/m5\",\"movieFile\":{\"path\":\"" + fwd + "\"}}]");
        if (m == "GET") return ArrOk("[]");
        return ArrOk("{\"id\":5}");
    };
    int seerrFactory = 0;
    env.Svc.SeerrClientFactory = (u, k) => { seerrFactory++; var c = new SeerrClient(u, k); c.Sender = req => ArrOk("{\"title\":\"x\",\"mediaInfo\":{\"status\":4,\"requests\":[]}}"); return c; };
    Check("AC6a archived via Radarr", env.Svc.StubItemCore(mv).ok);
    Check("AC6a Radarr link recorded", env.Reg.FindByItem(mv.Id.ToString()).RadarrMovieId == 5);
    Check("AC6a NO Seerr advisory when Radarr carries the promise", seerrFactory == 0, "factory=" + seerrFactory);
    // no Radarr link: Seerr is the only fallback - the advisory must run
    var data2 = Path.Combine(tmpRoot, "ac6b-" + Guid.NewGuid().ToString("N"));
    var pth2 = BigFile(Path.Combine(data2, "Movie", "movie.mkv"), 400000);
    var mv2 = MovieFile(pth2, "AC6b");
    var env2 = MakeEnv(item: mv2, data: data2, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.SeerrEnabled = true; c.SeerrUrl = "http://seerr.test"; c.SeerrApiKey = "sk"; });
    env2.Svc.Sender = req => req.Method.ToString() == "GET" && req.RequestUri.PathAndQuery == "/api/v3/movie" ? ArrOk("[]") : ArrOk("[]");
    int seerrFactory2 = 0;
    env2.Svc.SeerrClientFactory = (u, k) => { seerrFactory2++; var c = new SeerrClient(u, k); c.Sender = req => ArrOk("{\"title\":\"x\",\"mediaInfo\":{\"status\":4,\"requests\":[]}}"); return c; };
    Check("AC6b archived without a provider link", env2.Svc.StubItemCore(mv2).ok && env2.Reg.FindByItem(mv2.Id.ToString()).RadarrMovieId == null);
    Check("AC6b Seerr advisory runs when Seerr is the only fallback", seerrFactory2 >= 1, "factory=" + seerrFactory2);
});

Test("AC7 targeted path lookup keeps shared-file detection exact and fails closed", () =>
{
    var data = Path.Combine(tmpRoot, "ac7-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "shared.mkv"), 400000);
    var mv = MovieFile(pth, "AC7");
    var mv2 = MovieFile(pth, "AC7b"); // SAME file, second library item
    Func<MediaBrowser.Controller.Entities.InternalItemsQuery, List<BaseItem>> pathAware = q =>
    {
        var all = new List<BaseItem> { mv, mv2 };
        // Path honoured -> exact answer; a Path-less enumeration UNDER-delivers on purpose,
        // so only the TARGETED lookup can produce the count of 2 (removing the targeted
        // branch would silently archive a shared file and fail this check).
        return q != null && !string.IsNullOrEmpty(q.Path) ? all.Where(i => string.Equals(i.Path, q.Path, StringComparison.OrdinalIgnoreCase)).ToList() : new List<BaseItem> { mv };
    };
    var env = MakeEnv(item: mv, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return pathAware(a[0] as MediaBrowser.Controller.Entities.InternalItemsQuery);
        if (m.Name == "GetItemById") return a[0] is Guid g ? new[] { mv, mv2 }.FirstOrDefault(i => i.Id == g) : null;
        return null;
    });
    var (ok, msg) = env.Svc.StubItemCore(mv);
    Check("AC7 shared file refused via the targeted lookup", !ok && (msg ?? "").Contains("shared"), msg);
    // the library IGNORES the Path filter: the enumeration fallback must still count exactly
    var data2 = Path.Combine(tmpRoot, "ac7b-" + Guid.NewGuid().ToString("N"));
    var pth2 = BigFile(Path.Combine(data2, "shared.mkv"), 400000);
    var mvB = MovieFile(pth2, "AC7c");
    var mvB2 = MovieFile(pth2, "AC7d");
    var env2 = MakeEnv(item: mvB, data: data2, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data2);
        if (m.Name == "GetItemList") return new List<BaseItem> { mvB, mvB2 }; // Path filter ignored
        if (m.Name == "GetItemById") return a[0] is Guid g ? new[] { mvB, mvB2 }.FirstOrDefault(i => i.Id == g) : null;
        return null;
    });
    var (ok2, msg2) = env2.Svc.StubItemCore(mvB);
    Check("AC7 shared file refused via the fallback when Path is unsupported", !ok2 && (msg2 ?? "").Contains("shared"), msg2);
    // a library that cannot answer at all: fail closed, never assume "not shared"
    var data3 = Path.Combine(tmpRoot, "ac7c-" + Guid.NewGuid().ToString("N"));
    var pth3 = BigFile(Path.Combine(data3, "T.mkv"), 400000);
    var mvC = MovieFile(pth3, "AC7e");
    var env3 = MakeEnv(item: mvC, data: data3, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data3);
        if (m.Name == "GetItemList") throw new InvalidOperationException("boom");
        if (m.Name == "GetItemById") return a[0] is Guid g && g == mvC.Id ? mvC : null;
        return null;
    });
    var (ok3, msg3) = env3.Svc.StubItemCore(mvC);
    Check("AC7 unqueryable library fails closed", !ok3 && (msg3 ?? "").Contains("Cannot verify"), msg3);
    // single item, Path honoured: archives normally
    var data4 = Path.Combine(tmpRoot, "ac7d-" + Guid.NewGuid().ToString("N"));
    var pth4 = BigFile(Path.Combine(data4, "T.mkv"), 400000);
    var mvD = MovieFile(pth4, "AC7f");
    var env4 = MakeEnv(item: mvD, data: data4, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data4);
        if (m.Name == "GetItemList")
        {
            var q = a[0] as MediaBrowser.Controller.Entities.InternalItemsQuery;
            return q != null && !string.IsNullOrEmpty(q.Path) && !string.Equals(q.Path, pth4, StringComparison.OrdinalIgnoreCase) ? new List<BaseItem>() : new List<BaseItem> { mvD };
        }
        if (m.Name == "GetItemById") return a[0] is Guid g && g == mvD.Id ? mvD : null;
        return null;
    });
    Check("AC7 single item archives via the targeted lookup", env4.Svc.StubItemCore(mvD).ok);
});

Test("AC8 batch provider caches: one listing scan per batch, not per child", () =>
{
    // Sonarr season batch: 3 episodes, 600 series, 24 episodes in Sonarr
    var data = Path.Combine(tmpRoot, "ac8a-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var eps = new List<FakeEpisode>();
    for (int i = 1; i <= 3; i++)
    {
        var e = new FakeEpisode(); e.Id = Guid.NewGuid(); e.Name = "E" + i; e.ParentId = season.Id;
        e.ParentIndexNumber = 1; e.IndexNumber = i;
        e.Path = BigFile(Path.Combine(showDir, "S01E" + i.ToString("D2") + ".mkv"), 400000);
        eps.Add(e);
    }
    var children = new List<BaseItem> { season };
    children.AddRange(eps);
    var seriesJson = new Newtonsoft.Json.Linq.JArray();
    for (int i = 1; i <= 600; i++) seriesJson.Add(new Newtonsoft.Json.Linq.JObject { ["id"] = i, ["path"] = i == 42 ? showDir.Replace('\\', '/') : "/tv/show" + i });
    var epsJson = new Newtonsoft.Json.Linq.JArray();
    for (int i = 1; i <= 24; i++)
        epsJson.Add(new Newtonsoft.Json.Linq.JObject { ["id"] = 100 + i, ["seasonNumber"] = 1, ["episodeNumber"] = i, ["episodeFileId"] = 900 + i,
            ["episodeFile"] = new Newtonsoft.Json.Linq.JObject { ["id"] = 900 + i, ["path"] = Path.Combine(showDir, "S01E" + i.ToString("D2") + ".mkv").Replace('\\', '/') } });
    int seriesGets = 0, epGets = 0;
    var env = MakeEnv(item: season, data: data, cfg: c => { c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; c.UnmonitorOnStub = false; }, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
        return null;
    });
    env.Svc.Sender = req =>
    {
        var q = req.RequestUri.PathAndQuery; var m = req.Method.ToString();
        if (m == "GET" && q == "/api/v3/series") { seriesGets++; return ArrOk(seriesJson.ToString()); }
        if (m == "GET" && q.StartsWith("/api/v3/episode?")) { epGets++; return ArrOk(epsJson.ToString()); }
        if (m == "PUT") return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NoContent);
        return ArrOk("[]");
    };
    var (a, al, pu, sk, fl, pp) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()));
    Check("AC8a all three episodes archived", a == 3 && fl.Count == 0, "a=" + a + " fl=" + string.Join("|", fl));
    Check("AC8a series listing scanned exactly once for the batch", seriesGets == 1, "seriesGets=" + seriesGets);
    Check("AC8a episode listing scanned exactly once per series", epGets == 1, "epGets=" + epGets);
    // bulk 8 movies through the real RunBulk pipeline: the movie listing is scanned once
    var data2 = Path.Combine(tmpRoot, "ac8b-" + Guid.NewGuid().ToString("N"));
    var movies = new List<FakeMovie>();
    for (int i = 1; i <= 8; i++)
    {
        var mv = new FakeMovie(); mv.Id = Guid.NewGuid(); mv.Name = "B" + i;
        mv.Path = BigFile(Path.Combine(data2, "Movie" + i, "movie.mkv"), 400000);
        movies.Add(mv);
    }
    var moviesJson = new Newtonsoft.Json.Linq.JArray();
    for (int i = 1; i <= 600; i++)
    {
        var benchIdx = i >= 501 && i <= 508 ? i - 500 : 0;
        var folder = benchIdx > 0 ? Path.Combine(data2, "Movie" + benchIdx).Replace('\\', '/') : "/movies/m" + i;
        var fpath = benchIdx > 0 ? Path.Combine(data2, "Movie" + benchIdx, "movie.mkv").Replace('\\', '/') : "/movies/m" + i + "/m.mkv";
        moviesJson.Add(new Newtonsoft.Json.Linq.JObject { ["id"] = i, ["path"] = folder, ["movieFile"] = new Newtonsoft.Json.Linq.JObject { ["path"] = fpath } });
    }
    var env2 = MakeEnv(item: movies[0], data: data2, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; c.UnmonitorOnStub = false; }, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data2);
        if (m.Name == "GetItemList")
        {
            var q = a[0] as MediaBrowser.Controller.Entities.InternalItemsQuery;
            return q != null && !string.IsNullOrEmpty(q.Path) ? movies.Where(x => string.Equals(x.Path, q.Path, StringComparison.OrdinalIgnoreCase)).ToList() : movies.ToList();
        }
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? movies.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    int radarrGets = 0;
    env2.Svc.Sender = req =>
    {
        var q = req.RequestUri.PathAndQuery; var m = req.Method.ToString();
        if (m == "GET" && q == "/api/v3/movie") { radarrGets++; return ArrOk(moviesJson.ToString()); }
        if (m == "GET") { radarrGets++; return ArrOk("[]"); }
        radarrGets++;
        return ArrOk("{\"id\":1}");
    };
    var http = MakeHttpContext(env2.Svc, "/Items/Delete", "DELETE", string.Join(",", movies.Select(x => x.Id)), userId: env2.User.Id);
    var res = RunBulk(env2.Svc, http, movies.Select(x => x.Id.ToString()).ToArray());
    Check("AC8b bulk archived all eight", BulkStatus(res) == 204, res.GetType().Name + " | " + BulkText(res));
    Check("AC8b movie listing scanned exactly once for the bulk selection", radarrGets == 1, "radarrGets=" + radarrGets);
});

// ================= batch-scoped caches, Mutate identity, notice corrections =================
Test("SW9a batch provider caches belong to the batch's own async flow (concurrent batches never share; non-batch paths always read fresh)", () =>
{
    var data = Path.Combine(tmpRoot, "sw9a-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var dir1 = Path.Combine(data, "M1"); var dir2 = Path.Combine(data, "M2");
    var p1 = BigFile(Path.Combine(dir1, "movie.mkv"), 400000);
    var p2 = BigFile(Path.Combine(dir2, "movie.mkv"), 400000);
    var m1 = MovieFile(p1, "SW9a1"); var m2 = MovieFile(p2, "SW9a2");
    var env = MakeEnv(item: m1, data: data, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; },
        libOverride: (m, a) =>
        {
            if (m.Name == "GetVirtualFolders") return VFs(data);
            if (m.Name == "GetItemList") return new List<BaseItem> { m1, m2 };
            if (m.Name == "GetItemById") return a[0] is Guid g && (g == m1.Id || g == m2.Id) ? (g == m1.Id ? (BaseItem)m1 : m2) : null;
            return null;
        });
    var fwd1 = p1.Replace('\\', '/'); var fwd2 = p2.Replace('\\', '/');
    var dir1f = dir1.Replace('\\', '/'); var dir2f = dir2.Replace('\\', '/');
    int listingGets = 0;
    var m2InListing = new[] { true }; // provider reorganization switch, flipped between the two flows
    env.Svc.Sender = req =>
    {
        var q = req.RequestUri.PathAndQuery;
        if (req.Method.ToString() == "GET" && q == "/api/v3/movie")
        {
            listingGets++;
            var arr = new Newtonsoft.Json.Linq.JArray();
            arr.Add(Newtonsoft.Json.Linq.JObject.Parse("{\"id\":1,\"path\":\"" + dir1f + "\",\"movieFile\":{\"path\":\"" + fwd1 + "\"}}"));
            if (m2InListing[0]) arr.Add(Newtonsoft.Json.Linq.JObject.Parse("{\"id\":2,\"path\":\"" + dir2f + "\",\"movieFile\":{\"path\":\"" + fwd2 + "\"}}"));
            return ArrOk(arr.ToString());
        }
        return ArrOk("[]");
    };
    var scannedA = new System.Threading.ManualResetEventSlim(false);
    var doneB = new System.Threading.ManualResetEventSlim(false);
    Exception errA = null; var rA = (ok: false, message: ""); 
    var taskA = System.Threading.Tasks.Task.Run(() =>
    {
        try
        {
            // flow A: one archival batch scope - its listing scan belongs to THIS flow
            using (env.Svc.BeginProviderCacheScope())
            {
                rA = env.Svc.StubItemCore(m1);
                scannedA.Set();
                doneB.Wait(); // keep the scope open across flow B's archive
            }
        }
        catch (Exception ex) { errA = ex; scannedA.Set(); }
    });
    Check("SW9a flow A archived", scannedA.Wait(10000) && errA == null && rA.ok, errA?.Message ?? rA.message);
    // provider reorganizes: m2 leaves Radarr. Flow B archives WITHOUT a scope (single-delete
    // path): it must scan FRESH and find nothing - a shared/stale cache would link m2.
    // finally: flow A waits INSIDE its scope - a B-side failure must never hang it.
    try
    {
        m2InListing[0] = false;
        var rB = env.Svc.StubItemCore(m2);
        Check("SW9a flow B archived (identity is best-effort)", rB.ok, rB.message);
    }
    finally { doneB.Set(); }
    taskA.Wait(10000);
    var e1 = env.Reg.FindByItem(m1.Id.ToString());
    var e2 = env.Reg.FindByItem(m2.Id.ToString());
    Check("SW9a batch A linked its movie", e1 != null && e1.RadarrMovieId == 1, e1?.RadarrMovieId?.ToString() ?? "null");
    Check("SW9a non-batch flow B saw the FRESH listing (no stale-cache link)", e2 != null && e2.RadarrMovieId == null, e2?.RadarrMovieId?.ToString() ?? "null");
    // A's scan = 1 request (the full listing); B's fresh scan = 1 request.
    // A shared cache would leave B at 0 extra requests.
    Check("SW9a flow B re-scanned instead of reusing A's listing", listingGets == 2, "listingGets=" + listingGets);
});

Test("SW9b provider identity writes reload under the registry lock (a concurrent entry change is never clobbered)", () =>
{
    var data = Path.Combine(tmpRoot, "sw9b-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "T", "Movie.mkv"), 400000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data, cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; });
    var fwd = pth.Replace('\\', '/');
    var folder = Path.GetDirectoryName(pth).Replace('\\', '/');
    env.Svc.Sender = req =>
    {
        var q = req.RequestUri.PathAndQuery;
        if (req.Method.ToString() == "GET" && q == "/api/v3/movie")
        {
            // MID-LOOKUP: something else changes the live entry (watch state, a marker
            // flag, an identity). The archive-time identity write must reload under the
            // lock - never overwrite the live entry with this stale pre-lookup copy.
            env.Reg.Mutate(item.Id.ToString(), x => x.WatchedBy = "concurrent-editor");
            return ArrOk("[{\"id\":9,\"path\":\"" + folder + "\",\"movieFile\":{\"path\":\"" + fwd + "\"}}]");
        }
        return ArrOk("{\"id\":9}");
    };
    Check("SW9b archived", env.Svc.StubItemCore(item).ok);
    var ent = env.Reg.FindByItem(item.Id.ToString());
    Check("SW9b identity recorded through Mutate", ent != null && ent.RadarrMovieId == 9, ent?.RadarrMovieId?.ToString() ?? "null");
    Check("SW9b concurrent entry change survived (no stale-copy clobber)", ent != null && ent.WatchedBy == "concurrent-editor", ent?.WatchedBy);
    Check("SW9b archive markers intact after the race", (item.Name ?? "").EndsWith(StubService.TitleMarker) && (item.Overview ?? "").StartsWith(StubService.OverviewNotice));
});

Test("SW9c restore sentence follows the play-to-restore flag only (both directions, legacy upgrade, zero provider queries)", () =>
{
    var data = Path.Combine(tmpRoot, "sw9c-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var ipath = Path.Combine(data, "e.mkv");
    WriteStub(ipath, "opSW9c");
    var it = new FakeEpisode { Id = Guid.NewGuid(), Name = "SW9cE", Path = ipath, ParentIndexNumber = 1, IndexNumber = 2 };
    reg.Put(new StubEntry { ItemId = it.Id.ToString(), Title = it.Name, Path = ipath, State = "stubbed", OpId = "opSW9c", Kind = "episode", SeriesName = "S", EpisodeText = "S01E02", StubbedAt = DateTime.UtcNow.ToString("o"), SonarrSeriesId = 7, SonarrEpisodeIds = "11", SonarrSharedFile = true, SeerrTmdbId = "555" });
    reg.Save();
    EventHandler<ItemChangeEventArgs> captured = null;
    PluginConfiguration cfgObj = null;
    var env = MakeEnv(item: it, data: data, reg: reg,
        cfg: c => { cfgObj = c; c.RestoreOnPlayback = true; c.SonarrUrl = "http://sonarr.test"; c.SonarrApiKey = "k"; c.SeerrEnabled = false; c.SeerrUrl = "http://seerr.test"; c.SeerrApiKey = "sk"; },
        libOverride: (m, a) =>
        {
            if (m.Name == "add_ItemUpdated") { captured = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
            if (m.Name == "GetVirtualFolders") return VFs(data);
            if (m.Name == "GetItemList") return new List<BaseItem> { it };
            if (m.Name == "GetItemById") return a[0] is Guid g && g == it.Id ? it : null;
            return null;
        });
    void Fire() { it.Overview = "user text"; it.Name = "plain"; captured?.Invoke(null, new ItemChangeEventArgs { Item = it }); }
    int providerCalls = 0;
    env.Svc.Sender = req => { providerCalls++; return ArrOk("[]"); }; // ANY provider call from the notice path fails the test
    var want = StubService.OverviewNotice + StubService.PlayRestoreNotice + "\n\nuser text";
    var bare = StubService.OverviewNotice + "\n\nuser text";
    Fire();
    Check("SW9c shared episode gets the SAME fixed sentence (the refusal is a play-time gate)", it.Overview == want, it.Overview);
    cfgObj.RestoreOnPlayback = false; // playback setting off
    Fire();
    Check("SW9c setting off drops the sentence", it.Overview == bare, it.Overview);
    cfgObj.RestoreOnPlayback = true; // and back on
    Fire();
    Check("SW9c setting on restores the sentence", it.Overview == want, it.Overview);
    // ---- resweep: the flag flip corrects BOTH directions; provider config NEVER moves it ----
    cfgObj.RestoreOnPlayback = false;
    env.Svc.ResweepRestoreSentences();
    Check("SW9c resweep off drops the sentence", it.Overview == bare, it.Overview);
    cfgObj.RestoreOnPlayback = true;
    env.Svc.ResweepRestoreSentences();
    Check("SW9c resweep on restores the sentence", it.Overview == want, it.Overview);
    cfgObj.SonarrUrl = ""; cfgObj.SeerrEnabled = false; // provider config removed mid-stub
    env.Svc.ResweepRestoreSentences();
    Check("SW9c provider config gone: sentence UNCHANGED (self-qualifying)", it.Overview == want, it.Overview);
    Check("SW9c notice path made ZERO provider calls", providerCalls == 0, "calls=" + providerCalls);
    // ---- legacy wording upgraded to the fixed sentence; user text kept ----
    it.Overview = StubService.OverviewNotice + StubService.LegacyPlayRestoreNotice + "user text";
    env.Svc.ResweepRestoreSentences();
    Check("SW9c legacy promise upgraded to the fixed sentence", it.Overview == want, it.Overview);
    it.Overview = StubService.OverviewNotice + StubService.LegacyNoProviderRestoreNotice + "user text";
    env.Svc.ResweepRestoreSentences();
    Check("SW9c legacy manual wording upgraded too", it.Overview == want, it.Overview);
    cfgObj.RestoreOnPlayback = false;
    env.Svc.ResweepRestoreSentences();
    Check("SW9c legacy manual + setting off -> bare notice", it.Overview == bare, it.Overview);
    cfgObj.RestoreOnPlayback = true;
    // a restored (non-stubbed) entry is never re-noticed
    reg.Mutate(it.Id.ToString(), x => x.State = "restored");
    it.Overview = want;
    env.Svc.ResweepRestoreSentences();
    Check("SW9c restored entries keep their (stripped) state untouched", it.Overview == want, it.Overview);
    // ---- wiring: Jellyfin's own ConfigurationUpdated event drives the same sweep ----
    var data2 = Path.Combine(tmpRoot, "sw9c2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data2);
    var reg2 = new StubRegistry(data2);
    var pth2 = Path.Combine(data2, "m.mkv");
    WriteStub(pth2, "opSW9c2");
    var mv2 = MovieFile(pth2, "SW9c2");
    reg2.Put(new StubEntry { ItemId = mv2.Id.ToString(), Title = mv2.Name, Path = pth2, State = "stubbed", OpId = "opSW9c2", Kind = "movie", RadarrMovieId = 5, StubbedAt = DateTime.UtcNow.ToString("o") });
    reg2.Save();
    EventHandler<EventArgs> cfgUpdated = null;
    var cfgMgr = (MediaBrowser.Common.Configuration.IConfigurationManager)MakeProxy(typeof(MediaBrowser.Common.Configuration.IConfigurationManager), (m, a) =>
    {
        if (m.Name == "add_ConfigurationUpdated") { cfgUpdated = (EventHandler<EventArgs>)a[0]; return null; }
        return null;
    });
    var env2 = MakeEnv(item: mv2, data: data2, reg: reg2,
        cfg: c => { c.RadarrUrl = "http://radarr.test"; c.RadarrApiKey = "k"; },
        svcFactory: (lib, ud, users, r2, sess, log) => new StubService(lib, ud, users, r2, sess, log, null, cfgMgr),
        libOverride: (m, a) =>
        {
            if (m.Name == "GetVirtualFolders") return VFs(data2);
            if (m.Name == "GetItemList") return new List<BaseItem> { mv2 };
            if (m.Name == "GetItemById") return a[0] is Guid g && g == mv2.Id ? mv2 : null;
            return null;
        });
    Check("SW9c wiring subscribed", cfgUpdated != null);
    mv2.Overview = StubService.OverviewNotice + StubService.PlayRestoreNotice + "user text";
    Plugin.Config.RestoreOnPlayback = false; // settings change: play-to-restore off (the SAME object the sweep reads)
    cfgUpdated.Invoke(cfgMgr, EventArgs.Empty);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var want2 = StubService.OverviewNotice + "\n\nuser text"; // the sweep normalizes the missing paragraph break too
    while (mv2.Overview != want2 && sw.ElapsedMilliseconds < 5000) System.Threading.Thread.Sleep(20);
    Check("SW9c ConfigurationUpdated event drops the sentence (async, bounded wait)", mv2.Overview == want2, mv2.Overview + " after " + sw.ElapsedMilliseconds + "ms");
    Plugin.Config.RestoreOnPlayback = true; // and back on
    cfgUpdated.Invoke(cfgMgr, EventArgs.Empty);
    var want3 = StubService.OverviewNotice + StubService.PlayRestoreNotice + "\n\nuser text";
    sw.Restart();
    while (mv2.Overview != want3 && sw.ElapsedMilliseconds < 5000) System.Threading.Thread.Sleep(20);
    Check("SW9c ConfigurationUpdated event restores the sentence too", mv2.Overview == want3, mv2.Overview + " after " + sw.ElapsedMilliseconds + "ms");
});




Test("ET1 ItemUpdated detects a manual restore during library scans (file evidence, no provider, markers cleared, sibling untouched)", () =>
{
    var data = Path.Combine(tmpRoot, "et1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var pth = BigFile(Path.Combine(data, "m.mkv"), 400000); // real file back at the recorded path
    var it = MovieFile(pth);
    it.Name = "T [Archived]";
    it.Overview = StubService.OverviewNotice + StubService.PlayRestoreNotice + "\n\nuser text";
    it.Tags = new[] { StubService.ArchiveTag };
    var sibId = Guid.NewGuid().ToString();
    var dir2 = Path.Combine(data, "sub"); Directory.CreateDirectory(dir2);
    var sibPath = Path.Combine(dir2, "other.mkv"); WriteStub(sibPath, "opET1s");
    EventHandler<ItemChangeEventArgs> et1Fire = null;
    var env = MakeEnv(item: it, data: data, reg: reg, // ctor Reconcile runs against the EMPTY registry
        libOverride: (m, a) =>
        {
            if (m.Name == "add_ItemUpdated") { et1Fire = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
            if (m.Name == "GetVirtualFolders") return VFs(data);
            if (m.Name == "GetItemList") return new List<BaseItem> { it };
            if (m.Name == "GetItemById") return a[0] is Guid g && g == it.Id ? it : null;
            return null;
        });
    reg.Put(new StubEntry { ItemId = it.Id.ToString(), Title = "T", Path = pth, State = "stubbed", OpId = "opET1", Kind = "movie", TagAdded = true });
    reg.Put(new StubEntry { ItemId = sibId, Title = "other", Path = sibPath, State = "stubbed", OpId = "opET1s", Kind = "movie" });
    reg.Save();
    int providerCalls = 0;
    env.Svc.Sender = req => { providerCalls++; return ArrOk("[]"); };
    et1Fire?.Invoke(null, new ItemChangeEventArgs { Item = it });
    Check("ET1 state restored", reg.FindByItem(it.Id.ToString()).State == "restored", reg.FindByItem(it.Id.ToString()).State);
    Check("ET1 suffix cleared", it.Name == "T", it.Name);
    Check("ET1 notice cleared, user text kept", it.Overview == "user text", it.Overview);
    Check("ET1 tag cleared", !(it.Tags ?? Array.Empty<string>()).Contains(StubService.ArchiveTag), string.Join(",", it.Tags ?? Array.Empty<string>()));
    Check("ET1 no provider requests", providerCalls == 0, providerCalls.ToString());
    Check("ET1 sibling entry untouched (single entry, no full reconcile)", reg.FindByItem(sibId).State == "stubbed", reg.FindByItem(sibId).State);
});

Test("ET2 ItemUpdated with a healthy stub keeps re-applying markers (detection defers, existing behavior)", () =>
{
    var data = Path.Combine(tmpRoot, "et2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var pth = BigFile(Path.Combine(data, "m.mkv"), 4000);
    WriteStub(pth, "opET2"); // confirmed stub still in place
    var it = MovieFile(pth);
    EventHandler<ItemChangeEventArgs> fire = null;
    var env = MakeEnv(item: it, data: data, reg: reg,
        libOverride: (m, a) =>
        {
            if (m.Name == "add_ItemUpdated") { fire = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
            if (m.Name == "GetVirtualFolders") return VFs(data);
            if (m.Name == "GetItemList") return new List<BaseItem> { it };
            if (m.Name == "GetItemById") return a[0] is Guid g && g == it.Id ? it : null;
            return null;
        });
    reg.Put(new StubEntry { ItemId = it.Id.ToString(), Title = "T", Path = pth, State = "stubbed", OpId = "opET2", Kind = "movie" });
    reg.Save();
    int providerCalls = 0;
    env.Svc.Sender = req => { providerCalls++; return ArrOk("[]"); };
    fire?.Invoke(null, new ItemChangeEventArgs { Item = it });
    Check("ET2 state stays stubbed", reg.FindByItem(it.Id.ToString()).State == "stubbed", reg.FindByItem(it.Id.ToString()).State);
    Check("ET2 markers re-applied", it.Name == "T [Archived]" && (it.Overview ?? "").StartsWith(StubService.OverviewNotice) && (it.Tags ?? Array.Empty<string>()).Contains(StubService.ArchiveTag), it.Name);
    Check("ET2 no provider requests", providerCalls == 0, providerCalls.ToString());
});

Test("ET3 busy path defers detection to the next event (lock held by another thread; Monitor locks are reentrant per thread)", () =>
{
    var data = Path.Combine(tmpRoot, "et3-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var pth = BigFile(Path.Combine(data, "m.mkv"), 400000); // real file back
    var it = MovieFile(pth);
    EventHandler<ItemChangeEventArgs> fire = null;
    var env = MakeEnv(item: it, data: data, reg: reg,
        libOverride: (m, a) =>
        {
            if (m.Name == "add_ItemUpdated") { fire = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
            if (m.Name == "GetVirtualFolders") return VFs(data);
            if (m.Name == "GetItemList") return new List<BaseItem> { it };
            if (m.Name == "GetItemById") return a[0] is Guid g && g == it.Id ? it : null;
            return null;
        });
    reg.Put(new StubEntry { ItemId = it.Id.ToString(), Title = "T", Path = pth, State = "stubbed", OpId = "opET3", Kind = "movie" });
    reg.Save();
    env.Svc.Sender = req => ArrOk("[]");
    var lk = StubRegistry.PathLock(pth);
    var hold = new System.Threading.ManualResetEventSlim(false);
    var release = new System.Threading.ManualResetEventSlim(false);
    var holder = System.Threading.Tasks.Task.Run(() =>
    {
        System.Threading.Monitor.Enter(lk);
        hold.Set();
        release.Wait();
        System.Threading.Monitor.Exit(lk);
    });
    hold.Wait();
    try { fire?.Invoke(null, new ItemChangeEventArgs { Item = it }); }
    finally { release.Set(); holder.GetAwaiter().GetResult(); }
    Check("ET3 busy path deferred (state kept, markers re-applied as before)", reg.FindByItem(it.Id.ToString()).State == "stubbed", reg.FindByItem(it.Id.ToString()).State);
    fire?.Invoke(null, new ItemChangeEventArgs { Item = it });
    Check("ET3 next event detects the restore", reg.FindByItem(it.Id.ToString()).State == "restored", reg.FindByItem(it.Id.ToString()).State);
    Check("ET3 markers cleared after restore", it.Name == "T", it.Name);
});

Test("ET4 ItemAdded detects a purged title re-resolved with its real file back (id reused; no provider)", () =>
{
    var data = Path.Combine(tmpRoot, "et4-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var pth = BigFile(Path.Combine(data, "m.mkv"), 400000);
    var it = MovieFile(pth);
    EventHandler<ItemChangeEventArgs> fire = null;
    var env = MakeEnv(item: it, data: data, reg: reg,
        libOverride: (m, a) =>
        {
            if (m.Name == "add_ItemAdded") { fire = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
            if (m.Name == "GetVirtualFolders") return VFs(data);
            if (m.Name == "GetItemList") return new List<BaseItem> { it };
            if (m.Name == "GetItemById") return a[0] is Guid g && g == it.Id ? it : null;
            return null;
        });
    reg.Put(new StubEntry { ItemId = it.Id.ToString(), Title = "T", Path = pth, State = "deleted", OpId = "opET4", Kind = "movie" });
    reg.Save();
    int providerCalls = 0;
    env.Svc.Sender = req => { providerCalls++; return ArrOk("[]"); };
    fire?.Invoke(null, new ItemChangeEventArgs { Item = it });
    Check("ET4 purged+reacquired title restored via ItemAdded", reg.FindByItem(it.Id.ToString()).State == "restored", reg.FindByItem(it.Id.ToString()).State);
    Check("ET4 no provider requests", providerCalls == 0, providerCalls.ToString());
});

Test("ET5 ambiguous file keeps the state (neither confirmed stub nor confirmed real; markers re-applied)", () =>
{
    var data = Path.Combine(tmpRoot, "et5-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var pth = BigFile(Path.Combine(data, "m.mkv"), 120); // stub-sized, unsigned -> ambiguous
    var it = MovieFile(pth);
    EventHandler<ItemChangeEventArgs> fire = null;
    var env = MakeEnv(item: it, data: data, reg: reg,
        libOverride: (m, a) =>
        {
            if (m.Name == "add_ItemUpdated") { fire = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
            if (m.Name == "GetVirtualFolders") return VFs(data);
            if (m.Name == "GetItemList") return new List<BaseItem> { it };
            if (m.Name == "GetItemById") return a[0] is Guid g && g == it.Id ? it : null;
            return null;
        });
    reg.Put(new StubEntry { ItemId = it.Id.ToString(), Title = "T", Path = pth, State = "stubbed", OpId = "opET5", Kind = "movie" });
    reg.Save();
    env.Svc.Sender = req => ArrOk("[]");
    fire?.Invoke(null, new ItemChangeEventArgs { Item = it });
    Check("ET5 ambiguous keeps state stubbed", reg.FindByItem(it.Id.ToString()).State == "stubbed", reg.FindByItem(it.Id.ToString()).State);
    Check("ET5 markers re-applied", it.Name == "T [Archived]", it.Name);
});

Test("ET6 verified-missing stubbed entry flips to missing on the event (never called restored; markers not re-applied)", () =>
{
    var data = Path.Combine(tmpRoot, "et6-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var pth = Path.Combine(data, "gone.mkv"); // no file at all -> confirmed absence
    var it = MovieFile(pth);
    EventHandler<ItemChangeEventArgs> fire = null;
    var env = MakeEnv(item: it, data: data, reg: reg,
        libOverride: (m, a) =>
        {
            if (m.Name == "add_ItemUpdated") { fire = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
            if (m.Name == "GetVirtualFolders") return VFs(data);
            if (m.Name == "GetItemList") return new List<BaseItem> { it };
            if (m.Name == "GetItemById") return a[0] is Guid g && g == it.Id ? it : null;
            return null;
        });
    reg.Put(new StubEntry { ItemId = it.Id.ToString(), Title = "T", Path = pth, State = "stubbed", OpId = "opET6", Kind = "movie" });
    reg.Save();
    env.Svc.Sender = req => ArrOk("[]");
    fire?.Invoke(null, new ItemChangeEventArgs { Item = it });
    Check("ET6 state missing (not restored)", reg.FindByItem(it.Id.ToString()).State == "missing", reg.FindByItem(it.Id.ToString()).State);
    Check("ET6 markers not re-applied on the missing flip", it.Name == "T", it.Name);
});

// ================= container (series/season) derived indicators =================

bool CTHasTag(BaseItem i) => (i.Tags ?? Array.Empty<string>()).Any(t => string.Equals(t, StubService.ArchiveTag, StringComparison.OrdinalIgnoreCase));
string CTSidecar(string data, BaseItem i) => Path.Combine(data, "container-tag-" + i.Id);

Test("CONT1 fully archived season+series carry the leaf indicators; episode markers untouched; no container registry entries", () =>
{
    var data = Path.Combine(tmpRoot, "cont1-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show";
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id; e2.SeriesId = series.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2 };
    var env = MakeEnv(item: e1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1, e2 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    Check("CONT1 E1 archived", env.Svc.StubItemCore(e1).ok);
    Check("CONT1 partial: containers stay unmarked", season.Name == "Season 1" && series.Name == "Show" && !CTHasTag(season) && !CTHasTag(series), season.Name + " / " + series.Name);
    Check("CONT1 E2 archived", env.Svc.StubItemCore(e2).ok);
    Check("CONT1 season fully archived -> indicators", season.Name == "Season 1 [Archived]" && season.Overview.StartsWith(StubService.OverviewNotice, StringComparison.Ordinal) && CTHasTag(season), season.Name);
    Check("CONT1 series fully archived -> indicators", series.Name == "Show [Archived]" && series.Overview.StartsWith(StubService.OverviewNotice, StringComparison.Ordinal) && CTHasTag(series), series.Name);
    Check("CONT1 episode markers untouched", e1.Name == "E1 [Archived]" && e2.Name == "E2 [Archived]" && CTHasTag(e1) && CTHasTag(e2));
    Check("CONT1 no container registry entries (episodes only)", env.Reg.Snapshot().Count == 2, "count=" + env.Reg.Snapshot().Count);
    Check("CONT1 tag sidecars written for the containers", File.Exists(CTSidecar(data, season)) && File.Exists(CTSidecar(data, series)));
});

Test("CONT2 a newly added episode strips the container indicators again (episode markers kept)", () =>
{
    var data = Path.Combine(tmpRoot, "cont2-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show";
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id; e2.SeriesId = series.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2 };
    EventHandler<ItemChangeEventArgs> added = null;
    var env = MakeEnv(item: e1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemAdded") { added = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1, e2 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    Check("CONT2 both archived", env.Svc.StubItemCore(e1).ok && env.Svc.StubItemCore(e2).ok);
    Check("CONT2 season marked", season.Name == "Season 1 [Archived]");
    var e3 = new FakeEpisode(); e3.Id = Guid.NewGuid(); e3.Name = "E3"; e3.ParentId = season.Id; e3.SeriesId = series.Id;
    children.Add(e3);
    added?.Invoke(null, new ItemChangeEventArgs { Item = e3 });
    Check("CONT2 season stripped", season.Name == "Season 1" && !CTHasTag(season) && season.Overview == "", season.Name);
    Check("CONT2 series stripped", series.Name == "Show" && !CTHasTag(series) && series.Overview == "", series.Name);
    Check("CONT2 sidecars gone", !File.Exists(CTSidecar(data, season)) && !File.Exists(CTSidecar(data, series)));
    Check("CONT2 episode markers kept", e1.Name == "E1 [Archived]" && e2.Name == "E2 [Archived]");
});

Test("CONT3 a restored episode strips the container indicators (containers unmarked, others kept)", () =>
{
    var data = Path.Combine(tmpRoot, "cont3-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show";
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id; e2.SeriesId = series.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2 };
    EventHandler<ItemChangeEventArgs> upd = null;
    var env = MakeEnv(item: e1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { upd = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1, e2 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    Check("CONT3 both archived", env.Svc.StubItemCore(e1).ok && env.Svc.StubItemCore(e2).ok);
    Check("CONT3 season marked", season.Name == "Season 1 [Archived]" && series.Name == "Show [Archived]");
    BigFile(e1.Path); // the real file lands at E1's path
    upd?.Invoke(null, new ItemChangeEventArgs { Item = e1 }); // restore detection on the episode
    Check("CONT3 E1 restored + unmarked", EntryState(env.Reg, e1.Path) == "restored" && e1.Name == "E1" && !CTHasTag(e1), e1.Name);
    Check("CONT3 season stripped", season.Name == "Season 1" && !CTHasTag(season) && season.Overview == "", season.Name);
    Check("CONT3 series stripped", series.Name == "Show" && !CTHasTag(series), series.Name);
    Check("CONT3 sidecars gone", !File.Exists(CTSidecar(data, season)) && !File.Exists(CTSidecar(data, series)));
    Check("CONT3 E2 still archived + marked", e2.Name == "E2 [Archived]" && CTHasTag(e2) && EntryState(env.Reg, e2.Path) == "stubbed");
});

Test("CONT4 container re-apply is idempotent (refresh events never duplicate markers)", () =>
{
    var data = Path.Combine(tmpRoot, "cont4-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show";
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var children = new List<BaseItem> { e1 };
    EventHandler<ItemChangeEventArgs> upd = null;
    var env = MakeEnv(item: e1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { upd = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    Check("CONT4 archived", env.Svc.StubItemCore(e1).ok);
    Check("CONT4 season marked", season.Name == "Season 1 [Archived]");
    upd?.Invoke(null, new ItemChangeEventArgs { Item = series });
    upd?.Invoke(null, new ItemChangeEventArgs { Item = series });
    Check("CONT4 single suffix + single tag after refresh bounces", series.Name == "Show [Archived]" && series.Tags.Count(t => t == StubService.ArchiveTag) == 1, series.Name);
    Check("CONT4 single season suffix", season.Name.Split("[Archived]").Length == 2, season.Name);
});

Test("CONT5 a pre-existing user tag on a container is NEVER removed (sidecar proof required)", () =>
{
    var data = Path.Combine(tmpRoot, "cont5-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show";
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    season.Tags = new[] { "Archived" }; // the user tagged it long before the plugin ever did
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var children = new List<BaseItem> { e1 };
    var env = MakeEnv(item: e1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    Check("CONT5 archived", env.Svc.StubItemCore(e1).ok);
    Check("CONT5 season marked, user tag kept once", season.Name == "Season 1 [Archived]" && season.Tags.Count(t => t == StubService.ArchiveTag) == 1, string.Join(",", season.Tags ?? Array.Empty<string>()));
    Check("CONT5 season sidecar claims name+notice but NEVER the user's tag",
        File.Exists(CTSidecar(data, season)) && File.ReadAllText(CTSidecar(data, season)) == "name notice", File.Exists(CTSidecar(data, season)) ? File.ReadAllText(CTSidecar(data, season)) : "(none)");
    Check("CONT5 series sidecar claims all three (the plugin added them all)",
        File.Exists(CTSidecar(data, series)) && File.ReadAllText(CTSidecar(data, series)) == "name notice tag");
    // unarchive: the season keeps the USER's tag; the series loses OURS
    BigFile(e1.Path);
    var env2 = MakeEnv(item: e1, data: data, reg: env.Reg, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    _ = env2.Svc; // constructor runs Reconcile = the strip pass
    Check("CONT5 season: markers off, USER tag stays", season.Name == "Season 1" && CTHasTag(season) && season.Overview == "", season.Name);
    Check("CONT5 series: markers + our tag off", series.Name == "Show" && !CTHasTag(series) && series.Overview == "", series.Name);
});

Test("CONT6 fully archived container gets the ARCHIVED badge; strip puts the picture back", () =>
{
    var data = Path.Combine(tmpRoot, "cont6-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var art = Path.Combine(data, "series.png");
    using (var b = new SkiaSharp.SKBitmap(200, 120))
    {
        b.Erase(SkiaSharp.SKColors.Blue);
        using var img = SkiaSharp.SKImage.FromBitmap(b);
        using var d = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(art, d.ToArray());
    }
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show";
    series.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = art, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var children = new List<BaseItem> { e1 };
    var env = MakeEnv(item: e1, data: data, persistResult: true, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    Check("CONT6 archived", env.Svc.StubItemCore(e1).ok);
    Check("CONT6 series badged", StubBadge.IsBadgePath(data, series.ImageInfos[0].Path), series.ImageInfos[0].Path);
    Check("CONT6 badge stash exists", Directory.Exists(StubBadge.ImagesFolder(data, series.Id.ToString())));
    BigFile(e1.Path); // restore
    var env2 = MakeEnv(item: e1, data: data, reg: env.Reg, persistResult: true, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    _ = env2.Svc; // reconcile strips the episode -> ancestors recomputed
    Check("CONT6 series picture back to the original", series.ImageInfos[0].Path == art && !StubBadge.IsBadgePath(data, art), series.ImageInfos[0].Path);
    Check("CONT6 badge stash cleaned", !Directory.Exists(StubBadge.ImagesFolder(data, series.Id.ToString())));
});

Test("CONT7 an EMPTY series is never marked (fully archived needs at least one episode)", () =>
{
    var data = Path.Combine(tmpRoot, "cont7-" + Guid.NewGuid().ToString("N"));
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Empty Show";
    EventHandler<ItemChangeEventArgs> upd = null;
    var env = MakeEnv(item: series, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { upd = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return new List<BaseItem>(); // no episodes at all
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && g == series.Id ? (object)series : null;
        return null;
    });
    upd?.Invoke(null, new ItemChangeEventArgs { Item = series });
    Check("CONT7 empty series untouched", series.Name == "Empty Show" && !CTHasTag(series) && (series.Overview ?? "") == "", series.Name);
});

Test("CONT8 strip-only walks cost no episode queries on unmarked containers (library-scan hot path)", () =>
{
    var data = Path.Combine(tmpRoot, "cont8-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show";
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000); // real file, nothing archived
    var children = new List<BaseItem> { e1 };
    var queries = 0;
    EventHandler<ItemChangeEventArgs> added = null;
    var env = MakeEnv(item: e1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemAdded") { added = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") { queries++; return children; }
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id; e2.SeriesId = series.Id;
    children.Add(e2);
    added?.Invoke(null, new ItemChangeEventArgs { Item = e2 }); // new episode lands under an UNMARKED container
    Check("CONT8 no episode queries on the unmarked-container walk", queries == 0, "q=" + queries);
    Check("CONT8 containers untouched", season.Name == "Season 1" && series.Name == "Show" && !CTHasTag(season) && !CTHasTag(series));
});

Test("CONT9 a never-archived container is NEVER modified - user tags, a user-authored [Archived] suffix and a matching notice all survive (no persist)", () =>
{
    var data = Path.Combine(tmpRoot, "cont9-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid();
    // The user authored ALL of this themselves - the container was NEVER archived,
    // so the plugin has no sidecar proof and must not touch a single byte.
    series.Name = "Ordinary Show" + StubService.TitleMarker;                              // user-authored suffix
    series.Tags = new[] { "drama", "Archived" };                                          // "Archived" is the USER's tag
    series.Overview = StubService.OverviewNotice + "A perfectly normal description.";     // matching notice
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    season.Tags = new[] { "favorite" };
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000); // real file: nothing was EVER archived
    var children = new List<BaseItem> { e1 };
    var persists = 0;
    EventHandler<ItemChangeEventArgs> upd = null;
    var env = MakeEnv(item: e1, data: data, persistResult: true, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { upd = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1 }.FirstOrDefault(x => x.Id == g) : null;
        if (m.Name == "UpdateItemAsync") { persists++; return null; }
        return null;
    });
    upd?.Invoke(null, new ItemChangeEventArgs { Item = series }); // container update event -> RecomputeContainer
    upd?.Invoke(null, new ItemChangeEventArgs { Item = e1 });     // episode event -> strip-only ancestor walk
    Check("CONT9 series byte-identical: user suffix, user notice, user tags all survive",
        series.Name == "Ordinary Show" + StubService.TitleMarker
        && series.Overview == StubService.OverviewNotice + "A perfectly normal description."
        && series.Tags.SequenceEqual(new[] { "drama", "Archived" }), series.Name + " / " + series.Overview);
    Check("CONT9 season byte-identical", season.Name == "Season 1" && season.Tags.SequenceEqual(new[] { "favorite" }), season.Name);
    Check("CONT9 no persist, no sidecars", persists == 0 && !File.Exists(CTSidecar(data, series)) && !File.Exists(CTSidecar(data, season)), "p=" + persists);
});

Test("CONT10 user-authored container markers SURVIVE a full archive/restore cycle (sidecar claims only what the plugin added)", () =>
{
    var data = Path.Combine(tmpRoot, "cont10-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid();
    // The user authored the suffix, a healable bare-form notice AND an "Archived" tag
    // themselves, long before anything was archived. The plugin may only ever claim
    // what IT added - here nothing on the series at all, so no sidecar is ever
    // written, and self-heal never touches the user's notice.
    series.Name = "Show" + StubService.TitleMarker;
    series.Overview = StubService.OverviewNotice + "\n\nMy own description.";
    series.Tags = new[] { "Archived" };
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var children = new List<BaseItem> { e1 };
    EventHandler<ItemChangeEventArgs> upd = null;
    var env = MakeEnv(item: e1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { upd = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    Check("CONT10 archived", env.Svc.StubItemCore(e1).ok);
    Check("CONT10 user suffix+notice+tag intact while marked (self-heal gated on ownership)",
        series.Name == "Show" + StubService.TitleMarker && series.Overview == StubService.OverviewNotice + "\n\nMy own description." && CTHasTag(series), series.Name + " | " + series.Overview);
    Check("CONT10 series sidecar NEVER written (the plugin claimed nothing)", !File.Exists(CTSidecar(data, series)));
    Check("CONT10 season sidecar claims all three (plugin added them all)", File.ReadAllText(CTSidecar(data, season)) == "name notice tag");
    BigFile(e1.Path); // restore: the real file lands back at E1's path
    upd?.Invoke(null, new ItemChangeEventArgs { Item = e1 }); // -> strip-only ancestor walk
    Check("CONT10 user suffix SURVIVES the restore", series.Name == "Show" + StubService.TitleMarker, series.Name);
    Check("CONT10 user notice SURVIVES the restore", series.Overview == StubService.OverviewNotice + "\n\nMy own description.", series.Overview);
    Check("CONT10 user tag SURVIVES the restore + no sidecar ever", CTHasTag(series) && !File.Exists(CTSidecar(data, series)));
    Check("CONT10 season fully stripped", season.Name == "Season 1" && !CTHasTag(season) && season.Overview == "" && !File.Exists(CTSidecar(data, season)), season.Name);
});

Test("CONT11 failed sidecar writes RETRY on the next pass; a restore BEFORE the retry still strips on pending claims (no stale markers, no resurrection)", () =>
{
    var data = Path.Combine(tmpRoot, "cont11-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show"; series.Path = showDir;
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var children = new List<BaseItem> { e1 };
    EventHandler<ItemChangeEventArgs> upd = null;
    var env = MakeEnv(item: e1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { upd = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    // Occupy the SEASON sidecar path so its write fails (the series path stays clean).
    Directory.CreateDirectory(CTSidecar(data, season));
    Check("CONT11 archived; season sidecar write FAILED (claims remembered), series proof intact",
        env.Svc.StubItemCore(e1).ok && !File.Exists(CTSidecar(data, season)) && File.Exists(CTSidecar(data, series)));
    Directory.Delete(CTSidecar(data, season)); // the path frees up
    upd?.Invoke(null, new ItemChangeEventArgs { Item = season }); // container recompute -> marking pass retries the remembered claims
    Check("CONT11 retry lands on the next pass (markers already present, claims still written)",
        File.Exists(CTSidecar(data, season)) && File.ReadAllText(CTSidecar(data, season)) == "name notice tag",
        File.Exists(CTSidecar(data, season)) ? File.ReadAllText(CTSidecar(data, season)) : "(none)");
    BigFile(e1.Path); // restore
    upd?.Invoke(null, new ItemChangeEventArgs { Item = e1 }); // -> strip on the RETRIED proof
    Check("CONT11 restore strips on the retried proof (ownership was not lost)",
        season.Name == "Season 1" && !CTHasTag(season) && season.Overview == "" && !File.Exists(CTSidecar(data, season)), season.Name);
    Check("CONT11 series stripped too, both sidecars gone", series.Name == "Show" && !CTHasTag(series) && !File.Exists(CTSidecar(data, series)), series.Name);
    // ---- phase 2: restore BEFORE the retry succeeds - pending claims must still strip ----
    var data2 = Path.Combine(tmpRoot, "cont11b-" + Guid.NewGuid().ToString("N"));
    var showDir2 = Path.Combine(data2, "Show"); Directory.CreateDirectory(showDir2);
    var series2 = new FakeSeries(); series2.Id = Guid.NewGuid(); series2.Name = "Show"; series2.Path = showDir2;
    var season2 = new FakeSeason(); season2.Id = Guid.NewGuid(); season2.Name = "Season 1"; season2.ParentId = series2.Id; season2.Path = showDir2;
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E1"; e2.ParentId = season2.Id; e2.SeriesId = series2.Id;
    e2.Path = BigFile(Path.Combine(showDir2, "S01E01.mkv"), 400000);
    var children2 = new List<BaseItem> { e2 };
    EventHandler<ItemChangeEventArgs> upd2 = null;
    var env2 = MakeEnv(item: e2, data: data2, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { upd2 = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data2);
        if (m.Name == "GetItemList") return children2;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series2, season2, e2 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    Directory.CreateDirectory(CTSidecar(data2, season2)); // season proof stays PENDING (write fails)
    Check("CONT11b archived; season sidecar write failed (claims pending in memory)",
        env2.Svc.StubItemCore(e2).ok && !File.Exists(CTSidecar(data2, season2)));
    BigFile(e2.Path); // restore IMMEDIATELY - no marking pass lets the retry land
    upd2?.Invoke(null, new ItemChangeEventArgs { Item = e2 }); // -> strip-only ancestor walk
    Check("CONT11b restore strips the season on its PENDING claims - no stale markers",
        season2.Name == "Season 1" && !CTHasTag(season2) && season2.Overview == "", season2.Name + " | " + season2.Overview);
    upd2?.Invoke(null, new ItemChangeEventArgs { Item = season2 }); // container recompute after the strip
    Check("CONT11b no resurrection: pending claims cleared, sidecar never written",
        !File.Exists(CTSidecar(data2, season2)) && season2.Name == "Season 1" && !CTHasTag(season2));
});

// ================= discovery filtering (recommendations / home-screen rows) =================

// Runs the real filter end to end and answers the (possibly REASSIGNED) response
// value - arrays cannot be mutated in place, so the filter swaps ObjectResult.Value.
// path may carry a query string ("/Shows/NextUp?seriesId=...") - it is split onto
// the request exactly like the real pipeline.
async System.Threading.Tasks.Task<object> RunDiscovery(StubService svc, string method, string path, object resultValue, Action<PluginConfiguration> cfg = null)
{
    UseConfig(cfg);
    var ctx = new DefaultHttpContext();
    ctx.Request.Method = method;
    var q = path.IndexOf('?');
    ctx.Request.Path = q >= 0 ? path.Substring(0, q) : path;
    if (q >= 0) ctx.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString(path.Substring(q));
    var prov = new MapProvider();
    prov.Map(typeof(StubService), svc);
    ctx.RequestServices = prov;
    var actionContext = new Microsoft.AspNetCore.Mvc.ActionContext(ctx, new Microsoft.AspNetCore.Routing.RouteData(), new TestActionDescriptor());
    var execCtx = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(actionContext, new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(), new Dictionary<string, object>(), new TestActionDescriptor());
    // The real pipeline hands the action result back on the EXECUTED context (what
    // next() returns) - mirror that exactly instead of setting execCtx.Result.
    var okResult = new Microsoft.AspNetCore.Mvc.OkObjectResult(resultValue);
    // ctor arg 3 is the CONTROLLER (not the result); Result is a settable property.
    var aec = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext(actionContext, new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(), null) { Canceled = false, Result = okResult };
    await new DiscoveryFilter().OnActionExecutionAsync(execCtx, () => System.Threading.Tasks.Task.FromResult(aec));
    return okResult.Value;
}
MediaBrowser.Model.Dto.BaseItemDto Dto(Guid id, Jellyfin.Data.Enums.BaseItemKind type, string name = "X") =>
    new MediaBrowser.Model.Dto.BaseItemDto { Id = id, Type = type, Name = name };
MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto> QR(params MediaBrowser.Model.Dto.BaseItemDto[] items) =>
    new MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto>(0, items.Length, items.ToList());

Test("M25 badge repoint converges after an outer save reverts it (verify + re-stamp, bounded)", () =>
{
    var data = Path.Combine(tmpRoot, "m25-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth);
    byte[] orig;
    using (var b = new SkiaSharp.SKBitmap(120, 180))
    {
        b.Erase(SkiaSharp.SKColors.Blue);
        using var img = SkiaSharp.SKImage.FromBitmap(b);
        orig = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100).ToArray();
    }
    var providerPath = Path.Combine(data, "poster.png");
    File.WriteAllBytes(providerPath, orig);
    item.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = providerPath, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    var env = MakeEnv(item: item, data: data);
    Check("M25 archived", env.Svc.StubItemCore(item).ok);
    var iid = item.Id.ToString();
    var bp = StubBadge.BadgePathFor(data, iid, "Primary", false);
    var ii = item.ImageInfos.First(x => x.Type.ToString() == "Primary");
    Check("M25 repointed to badge at stub time", ii.Path == bp, ii.Path);
    // outer-save commit reverts the repoint (the live overwrite): row back at the provider path
    ii.Path = providerPath;
    Check("M25 overwrite re-stamped in one round", !env.Svc.RebadgeIfOverwritten(item));
    Check("M25 repoint restored", ii.Path == bp, ii.Path);
    Check("M25 holds on the confirming round", env.Svc.RebadgeIfOverwritten(item));
});
Test("M26 startup self-heal: fully-archived containers get markers + badge repoint WITHOUT an item event (no registry entry for them)", () =>
{
    var data = Path.Combine(tmpRoot, "m26-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show"; series.Path = showDir;
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    var spath = Path.Combine(showDir, "S01E01.mkv");
    WriteStub(spath, "op-m26");
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id; e1.Path = spath;
    byte[] poster;
    using (var b = new SkiaSharp.SKBitmap(120, 180))
    {
        b.Erase(SkiaSharp.SKColors.Blue);
        using var img = SkiaSharp.SKImage.FromBitmap(b);
        poster = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100).ToArray();
    }
    var posterPath = Path.Combine(showDir, "poster.png");
    File.WriteAllBytes(posterPath, poster);
    series.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = posterPath, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    season.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = posterPath, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    var reg = new StubRegistry(data);
    reg.Put(new StubEntry { ItemId = e1.Id.ToString(), Title = "E1", Path = spath, State = "stubbed", OpId = "op-m26", Kind = "episode", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var children = new List<BaseItem> { e1 };
    // NO add_ItemUpdated replay and NO post-ctor stub call: the containers must heal on the
    // constructor's startup passes alone (Reconcile never revisits containers - no registry entry).
    var env = MakeEnv(item: e1, data: data, reg: reg, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") return null;
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    var sPrimary = season.ImageInfos.First(x => x.Type.ToString() == "Primary").Path;
    var rPrimary = series.ImageInfos.First(x => x.Type.ToString() == "Primary").Path;
    Check("M26 season repointed to badge at startup", sPrimary == StubBadge.BadgePathFor(data, season.Id.ToString(), "Primary", false), sPrimary);
    Check("M26 series repointed to badge at startup", rPrimary == StubBadge.BadgePathFor(data, series.Id.ToString(), "Primary", false), rPrimary);
    Check("M26 container markers re-derived", File.Exists(CTSidecar(data, season)) && CTHasTag(series));
});
Test("M27 verify round: a restore landing between rounds is never re-badged (gate + fresh revalidation, same as every other badge entry)", () =>
{
    var data = Path.Combine(tmpRoot, "m27-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth);
    byte[] orig;
    using (var b = new SkiaSharp.SKBitmap(120, 180))
    {
        b.Erase(SkiaSharp.SKColors.Blue);
        using var img = SkiaSharp.SKImage.FromBitmap(b);
        orig = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100).ToArray();
    }
    var providerPath = Path.Combine(data, "poster.png");
    File.WriteAllBytes(providerPath, orig);
    item.ImageInfos = new[] { new MediaBrowser.Controller.Entities.ItemImageInfo { Path = providerPath, Type = MediaBrowser.Model.Entities.ImageType.Primary, DateModified = DateTime.UtcNow } };
    var env = MakeEnv(item: item, data: data);
    Check("M27 archived", env.Svc.StubItemCore(item).ok);
    var ii = item.ImageInfos.First(x => x.Type.ToString() == "Primary");
    var bp = StubBadge.BadgePathFor(data, item.Id.ToString(), "Primary", false);
    Check("M27 repointed to badge", ii.Path == bp, ii.Path);
    // A restore lands between rounds: state flips to restored (internal restore flows flip
    // BEFORE StripMarkers), the manifest still claims the badge, and an outer overwrite put
    // the row back at the provider path. The verify round must STOP - never re-badge.
    ii.Path = providerPath;
    env.Reg.Mutate(item.Id.ToString(), x => x.State = "restored");
    var outcome = env.Svc.VerifyBadgeRound(item.Id.ToString(), item);
    Check("M27 restored between rounds: verify round stops without re-stamping",
        outcome == StubService.BadgeVerifyOutcome.NotArchived && ii.Path == providerPath, outcome + " " + ii.Path);
    // Flip back to stubbed: the same round now converges again (repoints, next round confirms)
    env.Reg.Mutate(item.Id.ToString(), x => x.State = "stubbed");
    Check("M27 stubbed again: round re-stamps", env.Svc.VerifyBadgeRound(item.Id.ToString(), item) == StubService.BadgeVerifyOutcome.Restamped && ii.Path == bp, ii.Path);
    Check("M27 stubbed again: confirming round holds", env.Svc.VerifyBadgeRound(item.Id.ToString(), item) == StubService.BadgeVerifyOutcome.Holds);
    // Badge toggled OFF mid-loop: the round must respect the setting (the loop only ever
    // starts from an enabled apply; a disable between rounds stops it - no re-stamp)
    UseConfig(c => c.BadgeEnabled = false);
    ii.Path = providerPath; // overwritten again - a disabled round must leave it alone
    Check("M27 badge disabled: verify round stops without re-stamping",
        env.Svc.VerifyBadgeRound(item.Id.ToString(), item) == StubService.BadgeVerifyOutcome.NotArchived && ii.Path == providerPath, ii.Path);
});
Test("DIS1 NextUp/Suggestions rows drop archived episodes (registry source of truth; never refilled)", () =>
{
    var data = Path.Combine(tmpRoot, "dis1-" + Guid.NewGuid().ToString("N"));
    var env = MakeEnv(item: null, data: data);
    var a = Guid.NewGuid(); var b = Guid.NewGuid(); var c = Guid.NewGuid();
    PutEntry(env.Reg, a.ToString(), Path.Combine(data, "a.mkv"), "stubbed", "opDIS1a");
    PutEntry(env.Reg, c.ToString(), Path.Combine(data, "c.mkv"), "restored", "opDIS1c"); // restored = eligible again
    var dtoA = Dto(a, Jellyfin.Data.Enums.BaseItemKind.Episode, "A"); var dtoB = Dto(b, Jellyfin.Data.Enums.BaseItemKind.Episode, "B"); var dtoC = Dto(c, Jellyfin.Data.Enums.BaseItemKind.Episode, "C");
    var qr = QR(dtoA, dtoB, dtoC);
    RunDiscovery(env.Svc, "GET", "/Shows/NextUp", qr).GetAwaiter().GetResult();
    Check("DIS1 archived dropped, playable kept, order preserved", qr.Items.Count == 2 && qr.Items[0].Id == b && qr.Items[1].Id == c, string.Join(",", qr.Items.Select(i => i.Name)));
});

Test("DIS2 Latest list: stubbed + fully-archived series hidden; clean series and restored titles kept", () =>
{
    var data = Path.Combine(tmpRoot, "dis2-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show";
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id; e2.SeriesId = series.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2 };
    var mv = MovieFile(BigFile(Path.Combine(data, "mv.mkv"), 400000), "MV");
    var env = MakeEnv(item: e1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1, e2, mv }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    Check("DIS2 both episodes archived (series fully archived)", env.Svc.StubItemCore(e1).ok && env.Svc.StubItemCore(e2).ok);
    var mv2 = MovieFile(BigFile(Path.Combine(data, "mv2.mkv"), 400000), "MV2"); // restored entry
    PutEntry(env.Reg, mv2.Id.ToString(), mv2.Path, "restored", "opDIS2");
    // Real /Items/Latest answers BaseItemDto[] (arrays throw on RemoveAt - the filter
    // must swap ObjectResult.Value, so inspect the RETURNED value)
    var listIn = new MediaBrowser.Model.Dto.BaseItemDto[]
    {
        Dto(series.Id, Jellyfin.Data.Enums.BaseItemKind.Series, "Show"),
        Dto(e1.Id, Jellyfin.Data.Enums.BaseItemKind.Episode, "E1"),
        Dto(mv.Id, Jellyfin.Data.Enums.BaseItemKind.Movie, "MV"),   // no registry entry (never archived) -> kept
        Dto(mv2.Id, Jellyfin.Data.Enums.BaseItemKind.Movie, "MV2"), // restored -> kept
    };
    var list = (System.Collections.IEnumerable)RunDiscovery(env.Svc, "GET", "/Items/Latest", listIn).GetAwaiter().GetResult();
    var keptList = list.Cast<MediaBrowser.Model.Dto.BaseItemDto>().ToList();
    Check("DIS2 fully-archived series + stubbed episode hidden; clean + restored kept",
        keptList.Count == 2 && keptList.Any(x => x.Id == mv.Id) && keptList.Any(x => x.Id == mv2.Id), string.Join(",", keptList.Select(i => i.Name)));
});

Test("DIS3 partially archived series/season rows stay visible (conservative: never hide on doubt)", () =>
{
    var data = Path.Combine(tmpRoot, "dis3-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show";
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.ParentId = series.Id; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id; e1.SeriesId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id; e2.SeriesId = series.Id;
    e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000); // real file: partial archive
    var children = new List<BaseItem> { e1, e2 };
    var env = MakeEnv(item: e1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (object)new List<BaseItem> { series, season, e1, e2 }.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    Check("DIS3 E1 archived (series partial)", env.Svc.StubItemCore(e1).ok);
    var rows = new List<MediaBrowser.Model.Dto.BaseItemDto>
    {
        Dto(series.Id, Jellyfin.Data.Enums.BaseItemKind.Series, "Show"),
        Dto(season.Id, Jellyfin.Data.Enums.BaseItemKind.Season, "Season 1"),
    };
    RunDiscovery(env.Svc, "GET", "/Items/Latest", rows).GetAwaiter().GetResult();
    Check("DIS3 partial series + season rows kept", rows.Count == 2, string.Join(",", rows.Select(i => i.Name)));
});

Test("DIS4 setting off = native passthrough; non-suggestion routes and non-GET untouched; legacy routes filtered", () =>
{
    var data = Path.Combine(tmpRoot, "dis4-" + Guid.NewGuid().ToString("N"));
    var env = MakeEnv(item: null, data: data);
    var a = Guid.NewGuid();
    PutEntry(env.Reg, a.ToString(), Path.Combine(data, "a.mkv"), "stubbed", "opDIS4");
    var dto = Dto(a, Jellyfin.Data.Enums.BaseItemKind.Episode, "A");
    var q1 = QR(dto);
    RunDiscovery(env.Svc, "GET", "/Shows/NextUp", q1, c => c.HideArchivedFromSuggestions = false).GetAwaiter().GetResult();
    Check("DIS4 setting off: archived row untouched", q1.Items.Count == 1);
    var q2 = QR(dto);
    RunDiscovery(env.Svc, "POST", "/Shows/NextUp", q2).GetAwaiter().GetResult();
    Check("DIS4 non-GET untouched", q2.Items.Count == 1);
    var l1 = new List<MediaBrowser.Model.Dto.BaseItemDto> { dto };
    RunDiscovery(env.Svc, "GET", "/Items", l1).GetAwaiter().GetResult();
    Check("DIS4 library browsing route untouched", l1.Count == 1);
    var q3 = QR(dto);
    RunDiscovery(env.Svc, "GET", "/Users/some-user/Suggestions", q3).GetAwaiter().GetResult();
    Check("DIS4 legacy Suggestions route filtered", q3.Items.Count == 0);
});

Test("DIS5 movie Recommendations: REAL RecommendationDto, lazy outer sequence + lazy Items materialized and filtered", () =>
{
    var data = Path.Combine(tmpRoot, "dis5-" + Guid.NewGuid().ToString("N"));
    var env = MakeEnv(item: null, data: data);
    var a = Guid.NewGuid(); var b = Guid.NewGuid();
    PutEntry(env.Reg, a.ToString(), Path.Combine(data, "a.mkv"), "stubbed", "opDIS5");
    // Mirror the real controller: Ok(recommendations.Select(r => new RecommendationDto { Items = ... }))
    // - a LAZY outer sequence (re-enumerated by the serializer; mutating the categories
    // in place would be dropped). Items is IReadOnlyCollection<BaseItemDto> on the real DTO.
    static IEnumerable<MediaBrowser.Model.Dto.RecommendationDto> LazyCats(params MediaBrowser.Model.Dto.RecommendationDto[] xs)
    {
        foreach (var x in xs) yield return x; // lazy outer sequence, like the controller's Select
    }
    var lazyOuter = LazyCats(
        new MediaBrowser.Model.Dto.RecommendationDto { CategoryId = Guid.NewGuid(), Items = new List<MediaBrowser.Model.Dto.BaseItemDto> { Dto(a, Jellyfin.Data.Enums.BaseItemKind.Movie, "A"), Dto(b, Jellyfin.Data.Enums.BaseItemKind.Movie, "B") } },
        new MediaBrowser.Model.Dto.RecommendationDto { CategoryId = Guid.NewGuid(), Items = new List<MediaBrowser.Model.Dto.BaseItemDto>() });
    var result = RunDiscovery(env.Svc, "GET", "/Movies/Recommendations", lazyOuter).GetAwaiter().GetResult();
    // The filter must MATERIALIZE the outer sequence (assign a List) - a re-enumerated
    // lazy sequence would discard the per-category Items replacements.
    var outCats = result as List<MediaBrowser.Model.Dto.RecommendationDto>;
    Check("DIS5 outer sequence materialized + archived recommendation dropped, sibling kept, category count kept",
        outCats != null && outCats.Count == 2 && outCats[0].Items is List<MediaBrowser.Model.Dto.BaseItemDto> && outCats[0].Items.Count == 1 && ((System.Collections.IEnumerable)outCats[0].Items).Cast<MediaBrowser.Model.Dto.BaseItemDto>().First().Id == b);
});

Test("DIS7 series-scoped NextUp (?seriesId=) is exempt; global NextUp still filtered", () =>
{
    var data = Path.Combine(tmpRoot, "dis7-" + Guid.NewGuid().ToString("N"));
    var env = MakeEnv(item: null, data: data);
    var a = Guid.NewGuid();
    PutEntry(env.Reg, a.ToString(), Path.Combine(data, "a.mkv"), "stubbed", "opDIS7");
    var dto = Dto(a, Jellyfin.Data.Enums.BaseItemKind.Episode, "A");
    var scoped = QR(dto);
    RunDiscovery(env.Svc, "GET", "/Shows/NextUp?seriesId=" + Guid.NewGuid(), scoped).GetAwaiter().GetResult();
    Check("DIS7 series-scoped NextUp untouched (intentional in-series browsing)", scoped.Items.Count == 1);
    var global = QR(dto);
    RunDiscovery(env.Svc, "GET", "/Shows/NextUp", global).GetAwaiter().GetResult();
    Check("DIS7 global NextUp still filtered", global.Items.Count == 0);
});

Test("DIS6 settings page exposes the new option", () =>
{
    string html = FindConfigPage();
    html ??= "";
    Check("DIS6 HideArchivedFromSuggestions field present", html.Contains("name=\"HideArchivedFromSuggestions\""));
    Check("DIS6 default-on wording present", html.Contains("Hide archived content from recommendations and home-screen suggestions"));
});

// ================= archive fulfilment (renamed restorations / redundant archives) =================

StubEntry OnlyEntry(StubRegistry reg) => reg.Snapshot().Single();

Test("FF1 stub captures the native-identity snapshot (provider ids, library root; episode SPUK + S/E)", () =>
{
    var data = Path.Combine(tmpRoot, "ff1-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth, "FF1");
    item.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "42", ["Imdb"] = "tt1", ["Empty"] = " " };
    var env = MakeEnv(item: item, data: data);
    Check("FF1 archived", env.Svc.StubItemCore(item).ok);
    var e = OnlyEntry(env.Reg);
    Check("FF1 provider ids snapshotted, blank values dropped",
        e.IdentityProviderIds != null && e.IdentityProviderIds["Tmdb"] == "42" && e.IdentityProviderIds["Imdb"] == "tt1" && !e.IdentityProviderIds.ContainsKey("Empty"),
        e.IdentityProviderIds == null ? "(null)" : string.Join(",", e.IdentityProviderIds.Select(x => x.Key + "=" + x.Value)));
    Check("FF1 library root recorded", !string.IsNullOrEmpty(e.IdentityLibraryRoot), e.IdentityLibraryRoot);

    // episode: resolver-level series identity + season/episode numbers
    var data2 = Path.Combine(tmpRoot, "ff1b-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data2, "Show"); Directory.CreateDirectory(showDir);
    var ep = new FakeEpisode(); ep.Id = Guid.NewGuid(); ep.Name = "E01x02"; ep.SeriesId = Guid.NewGuid(); ep.SeriesName = "Show";
    ep.ParentIndexNumber = 1; ep.IndexNumber = 2; ep.SeriesPresentationUniqueKey = "tt9-lib9";
    ep.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var env2 = MakeEnv(item: ep, data: data2, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data2);
        if (m.Name == "GetItemList") return new List<BaseItem> { ep };
        if (m.Name == "GetItemById") return a[0] is Guid g && g == ep.Id ? ep : null;
        return null;
    });
    Check("FF1b episode archived", env2.Svc.StubItemCore(ep).ok);
    var e2 = OnlyEntry(env2.Reg);
    Check("FF1b series PUK + S/E snapshotted", e2.IdentitySeriesPuk == "tt9-lib9" && e2.IdentitySeason == 1 && e2.IdentityEpisode == 2 && e2.IdentityEpisodeEnd == null && e2.IdentityEpisodeRangeCaptured,
        e2.IdentitySeriesPuk + " S" + e2.IdentitySeason + "E" + e2.IdentityEpisode + " end=" + e2.IdentityEpisodeEnd + " cap=" + e2.IdentityEpisodeRangeCaptured);
});

// Shared harness for the fulfilment flows: one archived movie (Tmdb=77), replacement events fired
// manually. Returns the env plus the captured handlers and the DeleteItem call log.
// onDeleted (optional) runs inside the fake DeleteItem - the hook for simulating Jellyfin's
// synchronous inline ItemUpdated during deletion (FF14).
// onGetItemById (optional) runs inside the fake GetItemById before the default resolution -
// the hook for simulating a lookup failure (FF16).
(Env env, EventHandler<ItemChangeEventArgs> added, EventHandler<ItemChangeEventArgs> upd, List<(BaseItem item, object opts)> deletes, string oldPath, FakeMovie oldItem, string data)
FulfilEnv(string tag, Action<PluginConfiguration> cfg = null, Action<BaseItem> onDeleted = null, Action onGetItemById = null)
{
    var data = Path.Combine(tmpRoot, tag + "-" + Guid.NewGuid().ToString("N"));
    var oldPath = BigFile(Path.Combine(data, "Old.mkv"), 400000);
    var oldItem = MovieFile(oldPath, tag);
    oldItem.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "77" };
    EventHandler<ItemChangeEventArgs> added = null, upd = null;
    var deletes = new List<(BaseItem, object)>();
    var env = MakeEnv(item: oldItem, data: data, cfg: cfg, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemAdded") { added = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "add_ItemUpdated") { upd = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return new List<BaseItem> { oldItem };
        if (m.Name == "GetItemById") { onGetItemById?.Invoke(); return a[0] is Guid g && g == oldItem.Id ? oldItem : null; }
        if (m.Name == "DeleteItem") { deletes.Add(((BaseItem)a[0], a.Length > 1 ? a[1] : null)); onDeleted?.Invoke((BaseItem)a[0]); return null; }
        return null;
    });
    return (env, added, upd, deletes, oldPath, oldItem, data);
}
FakeMovie Replacement(string data, string name, string tmdb = "77")
{
    var p = BigFile(Path.Combine(data, name), 500000);
    var m = MovieFile(p, name);
    if (tmdb != null) m.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = tmdb };
    return m;
}

Test("FF2 renamed restoration, stub gone: identity-matched replacement retires the record via ItemAdded (Case A)", () =>
{
    var (env, added, _, deletes, oldPath, oldItem, data) = FulfilEnv("ff2");
    Check("FF2 archived", env.Svc.StubItemCore(oldItem).ok);
    File.Delete(oldPath); // the replacement arrives later under a new name
    var rep = Replacement(data, "New Name.mkv");
    rep.Overview = "sentinel";
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("FF2 record retired", env.Reg.Snapshot().Count == 0, string.Join(",", env.Reg.Snapshot().Select(x => x.State + ":" + x.Title)));
    Check("FF2 replacement file untouched", File.Exists(rep.Path) && new FileInfo(rep.Path).Length == 500000);
    Check("FF2 stale item cleanup entry-only", deletes.Count == 1 && ReferenceEquals(deletes[0].item, oldItem)
        && deletes[0].opts != null && deletes[0].opts.GetType().GetProperty("DeleteFileLocation")?.GetValue(deletes[0].opts) is false);
    Check("FF2 no metadata touched on the replacement", rep.Name == "New Name.mkv" && rep.Overview == "sentinel", rep.Name + " | " + rep.Overview);
});

Test("FF3 renamed restoration, ItemUpdated retry: the post-scrape update fulfills when the add event could not (ids arrive after ItemAdded)", () =>
{
    var (env, _, upd, _, oldPath, oldItem, data) = FulfilEnv("ff3");
    Check("FF3 archived", env.Svc.StubItemCore(oldItem).ok);
    File.Delete(oldPath);
    var rep = Replacement(data, "Renamed.mkv");
    upd?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("FF3 record retired on the update event", env.Reg.Snapshot().Count == 0);
});

Test("FF4 stub present alongside an independent replacement: only the verified plugin stub is removed (Case B)", () =>
{
    var (env, added, _, deletes, oldPath, oldItem, data) = FulfilEnv("ff4");
    Check("FF4 archived", env.Svc.StubItemCore(oldItem).ok);
    Check("FF4 stub file in place", File.Exists(oldPath) && StubFormat.Inspect(oldPath).IsConfirmedStub);
    var rep = Replacement(data, "Independent.mkv");
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("FF4 stub file removed", !File.Exists(oldPath));
    Check("FF4 stale library entry removed entry-only", deletes.Count == 1 && ReferenceEquals(deletes[0].item, oldItem)
        && deletes[0].opts != null && deletes[0].opts.GetType().GetProperty("DeleteFileLocation")?.GetValue(deletes[0].opts) is false);
    Check("FF4 record retired", env.Reg.Snapshot().Count == 0);
    Check("FF4 replacement untouched", File.Exists(rep.Path));
});

Test("FF5 episode identity: SPUK + season/episode must match exactly; provider ids only corroborate", () =>
{
    var (env, added, _, _, oldPath, oldItem, data) = FulfilEnv("ff5");
    Check("FF5 archived", env.Svc.StubItemCore(oldItem).ok);
    var root = OnlyEntry(env.Reg).IdentityLibraryRoot; // the entry's captured library root
    // re-point the entry at an episode identity (state missing: the file is gone)
    var epEntry = new StubEntry
    {
        ItemId = oldItem.Id.ToString(), Title = "E01x02", Path = oldPath, Kind = "episode", State = "missing",
        OpId = "opFF5", IdentitySeriesPuk = "tt9-lib9", IdentitySeason = 1, IdentityEpisode = 2,
        IdentityEpisodeEnd = null, IdentityEpisodeRangeCaptured = true,
        IdentityProviderIds = new Dictionary<string, string> { ["Tmdb"] = "555" },
        IdentityLibraryRoot = root, StubbedAt = DateTime.UtcNow.ToString("o")
    };
    // replace the movie entry with the episode entry
    env.Reg.Remove(oldItem.Id.ToString());
    env.Reg.Put(epEntry);
    env.Reg.Save();
    File.Delete(oldPath);
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    FakeEpisode NewEp(string file, int season, int episode, string puk = "tt9-lib9", string tmdb = "555")
    {
        var e = new FakeEpisode(); e.Id = Guid.NewGuid(); e.Name = file; e.SeriesId = Guid.NewGuid(); e.SeriesName = "Show";
        e.ParentIndexNumber = season; e.IndexNumber = episode; e.SeriesPresentationUniqueKey = puk;
        e.DateCreated = DateTime.UtcNow.AddSeconds(1); // postdates the entry's StubbedAt (fulfilment guard)
        if (tmdb != null) e.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = tmdb };
        e.Path = BigFile(Path.Combine(showDir, file), 400000);
        return e;
    }
    added?.Invoke(null, new ItemChangeEventArgs { Item = NewEp("S01E03.mkv", 1, 3) }); // wrong episode number
    Check("FF5 wrong episode number: kept", env.Reg.Snapshot().Count == 1);
    added?.Invoke(null, new ItemChangeEventArgs { Item = NewEp("S02E02.mkv", 2, 2) }); // wrong season
    Check("FF5 wrong season: kept", env.Reg.Snapshot().Count == 1);
    added?.Invoke(null, new ItemChangeEventArgs { Item = NewEp("Other Show.mkv", 1, 2, puk: "tt9-OTHER") }); // different series identity
    Check("FF5 different series PUK: kept", env.Reg.Snapshot().Count == 1);
    added?.Invoke(null, new ItemChangeEventArgs { Item = NewEp("Conflict.mkv", 1, 2, tmdb: "999") }); // conflicting provider id
    Check("FF5 conflicting provider id: kept", env.Reg.Snapshot().Count == 1);
    var good = NewEp("Rename S01E02.mkv", 1, 2);
    added?.Invoke(null, new ItemChangeEventArgs { Item = good });
    Check("FF5 exact episode identity: retired", env.Reg.Snapshot().Count == 0);
});

Test("AUD7 double-episode archive is NOT fulfilled by a single-episode replacement; exact range required", () =>
{
    var (env, added, _, _, oldPath, oldItem, data) = FulfilEnv("aud7");
    Check("AUD7 archived", env.Svc.StubItemCore(oldItem).ok);
    var root = OnlyEntry(env.Reg).IdentityLibraryRoot;
    var realOp = OnlyEntry(env.Reg).OpId;
    // re-point the entry at an archived double-episode identity (S01E01-E02), keep real op/path
    var epEntry = new StubEntry
    {
        ItemId = oldItem.Id.ToString(), Title = "E01-02", Path = oldPath, Kind = "episode", State = "stubbed",
        OpId = realOp, IdentitySeriesPuk = "tt9-lib9", IdentitySeason = 1, IdentityEpisode = 1,
        IdentityEpisodeEnd = 2, IdentityEpisodeRangeCaptured = true,
        IdentityProviderIds = new Dictionary<string, string> { ["Tmdb"] = "555" },
        IdentityLibraryRoot = root, StubbedAt = DateTime.UtcNow.ToString("o")
    };
    env.Reg.Remove(oldItem.Id.ToString()); env.Reg.Put(epEntry); env.Reg.Save();
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var single = new FakeEpisode(); single.Id = Guid.NewGuid(); single.Name = "S01E01"; single.SeriesId = Guid.NewGuid(); single.SeriesName = "Show";
    single.ParentIndexNumber = 1; single.IndexNumber = 1; single.IndexNumberEnd = null; single.SeriesPresentationUniqueKey = "tt9-lib9";
    single.DateCreated = DateTime.UtcNow.AddSeconds(1);
    single.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "555" };
    single.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    added?.Invoke(null, new ItemChangeEventArgs { Item = single });
    Check("AUD7 single-episode replacement does NOT retire double-episode record", env.Reg.Snapshot().Count == 1, "count=" + env.Reg.Snapshot().Count);
    Check("AUD7 stub still present", File.Exists(oldPath));

    var exact = new FakeEpisode(); exact.Id = Guid.NewGuid(); exact.Name = "S01E01-E02"; exact.SeriesId = Guid.NewGuid(); exact.SeriesName = "Show";
    exact.ParentIndexNumber = 1; exact.IndexNumber = 1; exact.IndexNumberEnd = 2; exact.SeriesPresentationUniqueKey = "tt9-lib9";
    exact.DateCreated = DateTime.UtcNow.AddSeconds(2);
    exact.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "555" };
    exact.Path = BigFile(Path.Combine(showDir, "S01E01-E02.mkv"), 400000);
    added?.Invoke(null, new ItemChangeEventArgs { Item = exact });
    Check("AUD7 exact range replacement retires record", env.Reg.Snapshot().Count == 0, "count=" + env.Reg.Snapshot().Count);
});

Test("AUD7 legacy episode identity without range capture is ambiguous and never matched", () =>
{
    var (env, added, _, _, oldPath, oldItem, data) = FulfilEnv("aud7leg");
    Check("AUD7leg archived", env.Svc.StubItemCore(oldItem).ok);
    var root = OnlyEntry(env.Reg).IdentityLibraryRoot;
    var realOp = OnlyEntry(env.Reg).OpId;
    var epEntry = new StubEntry
    {
        ItemId = oldItem.Id.ToString(), Title = "E01", Path = oldPath, Kind = "episode", State = "stubbed",
        OpId = realOp, IdentitySeriesPuk = "tt9-lib9", IdentitySeason = 1, IdentityEpisode = 1,
        IdentityEpisodeEnd = null, IdentityEpisodeRangeCaptured = false, // legacy: no range captured
        IdentityProviderIds = new Dictionary<string, string> { ["Tmdb"] = "555" },
        IdentityLibraryRoot = root, StubbedAt = DateTime.UtcNow.ToString("o")
    };
    env.Reg.Remove(oldItem.Id.ToString()); env.Reg.Put(epEntry); env.Reg.Save();
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var single = new FakeEpisode(); single.Id = Guid.NewGuid(); single.Name = "S01E01"; single.SeriesId = Guid.NewGuid(); single.SeriesName = "Show";
    single.ParentIndexNumber = 1; single.IndexNumber = 1; single.IndexNumberEnd = null; single.SeriesPresentationUniqueKey = "tt9-lib9";
    single.DateCreated = DateTime.UtcNow.AddSeconds(1);
    single.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "555" };
    single.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    added?.Invoke(null, new ItemChangeEventArgs { Item = single });
    Check("AUD7leg legacy ambiguous match refused", env.Reg.Snapshot().Count == 1, "count=" + env.Reg.Snapshot().Count);
});
Test("AUD10 transient lookup failure during restoration keeps markers retryable (no permanent stuck state)", () =>
{
    var data = Path.Combine(tmpRoot, "aud10-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "Movie.mkv");
    BigFile(pth, 400000); // definitely real (large, not a stub)

    var item = new FakeMovie();
    item.Id = Guid.NewGuid();
    item.Name = "Movie" + StubService.TitleMarker;
    item.Overview = StubService.OverviewNotice + "original";
    item.Tags = new[] { StubService.ArchiveTag };
    item.Path = pth;

    var failLookup = true;
    var env = MakeEnv(item: item, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemById")
        {
            if (failLookup) throw new InvalidOperationException("transient db failure");
            return a.Length > 0 && a[0] is Guid g && g == item.Id ? item : null;
        }
        if (m.Name == "GetItemList") return new List<BaseItem> { item };
        return null;
    });
    env.Reg.Put(new StubEntry { ItemId = item.Id.ToString(), Title = "Movie", Path = pth, Kind = "movie", State = "stubbed", OpId = "op-aud10" });
    env.Reg.Save();

    env.Svc.Reconcile();

    var e = env.Reg.FindByItem(item.Id.ToString());
    Check("AUD10 registry flipped to restored on file evidence", e != null && e.State == "restored", e?.State);
    Check("AUD10 markers pending so retry is possible (not permanent)", e != null && e.MarkersPending, "mp=" + e?.MarkersPending + " ap=" + e?.ApplyPending);

    // lookup recovers -> next reconcile strips markers
    failLookup = false;
    env.Svc.Reconcile();
    var e2 = env.Reg.FindByItem(item.Id.ToString());
    Check("AUD10 markers cleared after lookup recovery", e2 != null && e2.State == "restored" && !e2.MarkersPending && !e2.ApplyPending, "mp=" + e2?.MarkersPending + " ap=" + e2?.ApplyPending);
    Check("AUD10 title marker stripped", !item.Name.EndsWith(StubService.TitleMarker), item.Name);
});
Test("AUD4 repair does not mark real media as archived (file evidence required)", () =>
{
    var data = Path.Combine(tmpRoot, "aud4-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "Movie.mkv"), 400000);
    var item = new FakeMovie(); item.Id = Guid.NewGuid(); item.Name = "Movie"; item.Path = pth;
    var env = MakeEnv(item: item, data: data, libOverride: (m,a) => {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return new List<BaseItem>{item};
        if (m.Name == "GetItemById") return a.Length>0 && a[0] is Guid g && g==item.Id ? item : null;
        return null;
    });
    env.Reg.Put(new StubEntry { ItemId = item.Id.ToString(), Title = "Movie", Path = pth, Kind = "movie", State = "stubbed", OpId = "op-aud4" });
    env.Reg.Save();
    var r = env.Svc.RepairIndicators();
    Check("AUD4 did not mark real file as archived", !item.Name.EndsWith(StubService.TitleMarker), item.Name);
    Check("AUD4 counted as unresolved (evidence mismatch)", r.Unresolved >= 1, "unresolved=" + r.Unresolved);
    CheckRepairMsg("AUD4", r);
});

Test("AUD8 repair reports partially archived container when stripping stale indicators", () =>
{
    var data = Path.Combine(tmpRoot, "aud8-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show [Archived]"; series.Path = showDir; series.Overview = StubService.OverviewNotice; series.Tags = new[] { StubService.ArchiveTag };
    File.WriteAllText(CTSidecar(data, series), "name notice tag");
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.SeriesId = series.Id; e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.SeriesId = series.Id; e2.Path = BigFile(Path.Combine(showDir, "S01E02.mkv"), 400000);
    var children = new List<BaseItem> { e1, e2, series };
    var env = MakeEnv(item: e1, data: data, libOverride: (m,a) => {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length>0 && a[0] is Guid g ? (object)children.FirstOrDefault(x=>x.Id==g) : null;
        return null;
    });
    env.Reg.Put(new StubEntry { ItemId = e1.Id.ToString(), Title = "E1", Path = e1.Path, Kind = "episode", State = "stubbed", OpId = "op-aud8" });
    env.Reg.Save();
    var r = env.Svc.RepairIndicators();
    Check("AUD8 partial count reported", r.Partial >= 1, "partial=" + r.Partial + " repaired=" + r.Repaired + " checked=" + r.Checked);
    CheckRepairMsg("AUD8", r);
    Check("AUD8 stale container markers stripped", !series.Name.EndsWith(" [Archived]"), series.Name);
});
Test("AUD1 missing owned placeholder returns => stubbed; deleted tombstone preserved", () => {
    var data = Path.Combine(tmpRoot, "aud1-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "m.mkv"); WriteStub(pth, "op-aud1");
    var item = new FakeMovie(); item.Id = Guid.NewGuid(); item.Name = "M [Archived]"; item.Path = pth; item.Tags = new[] { StubService.ArchiveTag }; item.Overview = StubService.OverviewNotice;
    var env = MakeEnv(item: item, data: data, libOverride: (m,a)=>{ if(m.Name=="GetVirtualFolders") return VFs(data); if(m.Name=="GetItemById") return a.Length>0 && a[0] is Guid g && g==item.Id ? item : null; if(m.Name=="GetItemList") return new List<BaseItem>{item}; return null; });
    env.Reg.Put(new StubEntry { ItemId=item.Id.ToString(), Title="M", Path=pth, Kind="movie", State="missing", OpId="op-aud1" }); env.Reg.Save();
    env.Svc.Reconcile();
    Check("AUD1 missing+owned stub returns => stubbed", env.Reg.FindByItem(item.Id.ToString())?.State == "stubbed", env.Reg.FindByItem(item.Id.ToString())?.State);

    var data2 = Path.Combine(tmpRoot, "aud1b-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data2);
    var pth2 = Path.Combine(data2, "m2.mkv"); WriteStub(pth2, "op-aud1b");
    var item2 = new FakeMovie(); item2.Id = Guid.NewGuid(); item2.Name = "M2"; item2.Path = pth2;
    var env2 = MakeEnv(item: item2, data: data2, libOverride: (m,a)=>{ if(m.Name=="GetVirtualFolders") return VFs(data2); if(m.Name=="GetItemById") return a.Length>0 && a[0] is Guid g && g==item2.Id ? item2 : null; if(m.Name=="GetItemList") return new List<BaseItem>{item2}; return null; });
    env2.Reg.Put(new StubEntry { ItemId=item2.Id.ToString(), Title="M2", Path=pth2, Kind="movie", State="deleted", OpId="op-aud1b" }); env2.Reg.Save();
    env2.Svc.Reconcile();
    Check("AUD1 deleted tombstone preserved when stub reappears", env2.Reg.FindByItem(item2.Id.ToString())?.State == "deleted", env2.Reg.FindByItem(item2.Id.ToString())?.State);
});

Test("AUD5 modern confirmed placeholder missing op-id is refused (legacy still ok)", () =>
{
    var data = Path.Combine(tmpRoot, "aud5-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "x.mkv");
    // modern confirmed header but no op-id payload
    File.WriteAllText(pth, StubFormat.MagicPrefix + "\n");
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data);
    PutEntry(env.Reg, item.Id.ToString(), pth, "stubbed", "op-modern");
    var (ok, msg) = env.Svc.PurgeItem(item.Id.ToString());
    Check("AUD5 modern damaged/missing-opid refused", !ok && msg.Contains("match"), msg);
    Check("AUD5 file intact", File.Exists(pth));
});
Test("AUD13 recent unfinished playback by another user blocks auto-archival", () =>
{
    var data = Path.Combine(tmpRoot, "aud13-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "M.mkv"), 400000);
    var mv = MovieFile(pth, "M");
    var alice = HU.NewUser("alice");
    var bob = HU.NewUser("bob");
    object Ud(bool played, DateTime lastPlayed)
    {
        var o = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(HU.UserDataT);
        HU.UserDataT.GetProperty("Played")?.SetValue(o, played);
        HU.UserDataT.GetProperty("LastPlayedDate")?.SetValue(o, lastPlayed);
        return o;
    }
    // alice finished M 35 days ago; bob started playing it 10 minutes ago (unfinished).
    // Auto-archival must weigh the LAST ACTIVITY of every user, not just finished views.
    var ud = (IUserDataManager)MakeProxy(typeof(IUserDataManager), (m, a) => m.Name != "GetUserData" ? null
        : a[0] is User u && u.Id == alice.Id ? Ud(true, DateTime.UtcNow.AddDays(-35))
        : Ud(false, DateTime.UtcNow.AddMinutes(-10)));
    var env = MakeEnv(item: mv, data: data, cfg: c => c.AutoStubDaysOld = 30,
        userOverride: (m, a) =>
        {
            if (m.Name == "GetUsers") return new List<User> { alice, bob };
            if (m.Name == "GetUserById" && a[0].Equals(alice.Id)) return alice;
            return null;
        },
        svcFactory: (lib, _, users, reg, sess, log) => new StubService(lib, ud, users, reg, sess, log));
    env.Svc.AutoStubAsync(new Progress<double>(), System.Threading.CancellationToken.None).GetAwaiter().GetResult();
    Check("AUD13 blocked while bob's unfinished session is recent", !StubFormat.Inspect(pth).IsConfirmedStub && env.Reg.Snapshot().Count == 0,
        "stubbed=" + StubFormat.Inspect(pth).IsConfirmedStub + " entries=" + env.Reg.Snapshot().Count);

    // control: alice's old finished watch alone (no other user) still auto-archives
    var data2 = Path.Combine(tmpRoot, "aud13c-" + Guid.NewGuid().ToString("N"));
    var pth2 = BigFile(Path.Combine(data2, "M.mkv"), 400000);
    var mv2 = MovieFile(pth2, "M2");
    var env2 = MakeEnv(item: mv2, data: data2, cfg: c => c.AutoStubDaysOld = 30,
        userOverride: (m, a) =>
        {
            if (m.Name == "GetUsers") return new List<User> { alice };
            if (m.Name == "GetUserById" && a[0].Equals(alice.Id)) return alice;
            return null;
        },
        svcFactory: (lib, _, users, reg, sess, log) => new StubService(lib, ud, users, reg, sess, log));
    env2.Svc.AutoStubAsync(new Progress<double>(), System.Threading.CancellationToken.None).GetAwaiter().GetResult();
    Check("AUD13 control: old finished watch alone archives", env2.Reg.Snapshot().Count == 1 && StubFormat.Inspect(pth2).IsConfirmedStub,
        "entries=" + env2.Reg.Snapshot().Count + " stubbed=" + StubFormat.Inspect(pth2).IsConfirmedStub);
});
Test("AUD2/AUD9 crash recovery keeps the journal record under uncertain or ambiguous evidence", () =>
{
    // Case 1: inaccessible (uncertain) storage - the record must survive for a retry,
    // then complete once the evidence turns definite.
    var data = Path.Combine(tmpRoot, "aud2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = BigFile(Path.Combine(data, "unc.mkv"), 400000);
    var id = Guid.NewGuid().ToString();
    var reg = new StubRegistry(data);
    var env = MakeEnv(item: null, data: data, reg: reg); // ctor Reconcile: nothing to recover yet
    StubJournal.Upsert(data, new JournalEntry { OpId = "opAUD2", Phase = JournalPhase.Preparing, Action = "stub", ItemId = id, Path = pth, TempPath = pth + ".aod-opAUD2.tmp", CreatedAt = DateTime.UtcNow.ToString("o") });
    ArchiveFileProbe.TestSeam = p => p == pth ? ArchiveFileState.Uncertain : ArchiveFileProbe.ProbeReal(p);
    try { env.Svc.Reconcile(); }
    finally { ArchiveFileProbe.TestSeam = null; }
    Check("AUD2 uncertain evidence keeps the journal record", StubJournal.Load(data).Any(x => x.OpId == "opAUD2"));
    Check("AUD2 uncertain evidence invents no registry entry", reg.Snapshot().Count == 0, "entries=" + reg.Snapshot().Count);
    WriteStub(pth, "opAUD2"); // evidence now definite: the retained record completes the commit
    env.Svc.Reconcile();
    Check("AUD2 confirmed evidence completes the recovery", StubJournal.Load(data).Count == 0 && EntryState(reg, pth) == "stubbed",
        "journal=" + StubJournal.Load(data).Count + " state=" + (EntryState(reg, pth) ?? "null"));

    // Case 2: ambiguous file at the recorded path - neither stub nor definitely real:
    // keep the journal record and invent nothing.
    var data2 = Path.Combine(tmpRoot, "aud9-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data2);
    var pth2 = Path.Combine(data2, "amb.mkv");
    File.WriteAllBytes(pth2, new byte[1000]); // small unsigned file = ambiguous
    var reg2 = new StubRegistry(data2);
    var env2 = MakeEnv(item: null, data: data2, reg: reg2);
    StubJournal.Upsert(data2, new JournalEntry { OpId = "opAUD9", Phase = JournalPhase.Preparing, Action = "stub", ItemId = Guid.NewGuid().ToString(), Path = pth2, TempPath = pth2 + ".aod-opAUD9.tmp", CreatedAt = DateTime.UtcNow.ToString("o") });
    env2.Svc.Reconcile();
    Check("AUD9 ambiguous evidence keeps the journal record", StubJournal.Load(data2).Any(x => x.OpId == "opAUD9"));
    Check("AUD9 ambiguous evidence invents nothing", reg2.Snapshot().Count == 0 && File.Exists(pth2),
        "entries=" + reg2.Snapshot().Count + " file=" + File.Exists(pth2));
});
Test("AUD3 repointed old library item survives fulfilment (a moved item is never deleted)", () =>
{
    // Case A: stub present at the recorded path - the stub is removed and the record
    // retired, but the moved library item is NOT deleted (it no longer describes the stub).
    var (env, added, _, deletes, oldPath, oldItem, data) = FulfilEnv("aud3a");
    Check("AUD3a archived", env.Svc.StubItemCore(oldItem).ok);
    var rep = Replacement(data, "Restored.mkv");
    oldItem.Path = Path.Combine(data, "Moved Elsewhere.mkv"); // library repointed the old item
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("AUD3a moved item NOT deleted", deletes.Count == 0, "deletes=" + deletes.Count);
    Check("AUD3a stub removed and record retired", !File.Exists(oldPath) && env.Reg.Snapshot().Count == 0,
        "stub=" + File.Exists(oldPath) + " entries=" + env.Reg.Snapshot().Count);
    Check("AUD3a replacement untouched", File.Exists(rep.Path) && new FileInfo(rep.Path).Length == 500000);

    // Case B: recorded path definitely gone - the moved item is still not deleted.
    var (env2, added2, _, deletes2, oldPath2, oldItem2, data2) = FulfilEnv("aud3b");
    Check("AUD3b archived", env2.Svc.StubItemCore(oldItem2).ok);
    File.Delete(oldPath2); // placeholder gone before the replacement arrives
    var rep2 = Replacement(data2, "Restored2.mkv");
    oldItem2.Path = Path.Combine(data2, "Moved Elsewhere.mkv");
    added2?.Invoke(null, new ItemChangeEventArgs { Item = rep2 });
    Check("AUD3b moved item NOT deleted", deletes2.Count == 0, "deletes=" + deletes2.Count);
    Check("AUD3b record retired", env2.Reg.Snapshot().Count == 0, "entries=" + env2.Reg.Snapshot().Count);
    Check("AUD3b replacement untouched", File.Exists(rep2.Path));
});
Test("AUD12 throwing GetItemList leaves existing container indicators intact", () =>
{
    var data = Path.Combine(tmpRoot, "aud12-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show [Archived]"; series.Path = showDir;
    series.Overview = StubService.OverviewNotice; series.Tags = new[] { StubService.ArchiveTag };
    File.WriteAllText(CTSidecar(data, series), "name notice tag");
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.SeriesId = series.Id; e1.ParentId = series.Id;
    e1.Path = Path.Combine(showDir, "S01E01.mkv"); WriteStub(e1.Path, "op-aud12");
    EventHandler<ItemChangeEventArgs> upd = null;
    var env = MakeEnv(item: e1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { upd = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") throw new InvalidOperationException("db boom");
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == series.Id ? (object)series : g == e1.Id ? e1 : null) : null;
        return null;
    });
    env.Reg.Put(new StubEntry { ItemId = e1.Id.ToString(), Title = "E1", Path = e1.Path, Kind = "episode", State = "stubbed", OpId = "op-aud12" });
    env.Reg.Save();
    var r = env.Svc.RepairIndicators();
    Check("AUD12 repair kept the marked container untouched", series.Name == "Show [Archived]" && File.Exists(CTSidecar(data, series)), series.Name);
    Check("AUD12 unknown container evidence counted unresolved", r.Unresolved >= 1, "unresolved=" + r.Unresolved + " repaired=" + r.Repaired);
    CheckRepairMsg("AUD12", r);
    upd?.Invoke(null, new ItemChangeEventArgs { Item = series }); // event-driven recompute must not strip either
    Check("AUD12 recompute event kept the marked container untouched", series.Name == "Show [Archived]" && File.Exists(CTSidecar(data, series)), series.Name);
});
Test("AUD4 restored real media with stale registry state never marks the parent container archived", () =>
{
    var data = Path.Combine(tmpRoot, "aud4c-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show"; series.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.SeriesId = series.Id; e1.ParentId = series.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000); // REAL media back at the recorded path
    var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.SeriesId = series.Id; e2.ParentId = series.Id;
    e2.Path = Path.Combine(showDir, "S01E02.mkv"); WriteStub(e2.Path, "op-aud4c2"); // still archived
    var children = new List<BaseItem> { e1, e2, series };
    var reg = new StubRegistry(data);
    PutEntry(reg, e1.Id.ToString(), e1.Path, "stubbed", "op-aud4c1"); // stale: file evidence says restored
    PutEntry(reg, e2.Id.ToString(), e2.Path, "stubbed", "op-aud4c2");
    var env = MakeEnv(item: e1, data: data, reg: reg, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    Check("AUD4 stale stubbed state repaired from file evidence", env.Reg.FindByItem(e1.Id.ToString())?.State == "restored",
        env.Reg.FindByItem(e1.Id.ToString())?.State);
    var r = env.Svc.RepairIndicators();
    Check("AUD4 parent container NOT marked archived", !series.Name.EndsWith(StubService.TitleMarker), series.Name);
    Check("AUD4 no container sidecar written", !File.Exists(CTSidecar(data, series)));
    Check("AUD4 truly archived sibling untouched", StubFormat.Inspect(e2.Path).IsConfirmedStub && env.Reg.FindByItem(e2.Id.ToString())?.State == "stubbed",
        "e2state=" + env.Reg.FindByItem(e2.Id.ToString())?.State);
});
Test("AUD4 silent stub-to-real replacement: repair marks neither episode nor parent containers; state unchanged", () =>
{
    var data = Path.Combine(tmpRoot, "aud4d-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show", "Season 1"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show"; series.Path = Path.Combine(data, "Show");
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir; season.ParentId = series.Id; season.SeriesId = series.Id;
    var ep = new FakeEpisode(); ep.Id = Guid.NewGuid(); ep.Name = "E1"; ep.SeriesId = series.Id; ep.ParentId = season.Id;
    ep.Path = Path.Combine(showDir, "S01E01.mkv");
    BigFile(ep.Path, 400000); // the episode's original media, archived (stubbed) below
    var children = new List<BaseItem> { series, season, ep };
    var env = MakeEnv(item: ep, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    var stubRes = env.Svc.StubItemCore(ep);
    Check("AUD4d archived via service", stubRes.ok, stubRes.message);
    // silent replacement: real media at the recorded path - no item events, no reconcile, no scan
    BigFile(ep.Path, 400000);
    // indicators were applied legitimately at archive time (episode + both containers);
    // reset them so the repair pass is tested for RE-marking, not for its own idempotence
    ep.Name = "E1"; series.Name = "Show"; season.Name = "Season 1";
    var r = env.Svc.RepairIndicators();
    Check("AUD4d episode not marked from real media", !ep.Name.EndsWith(StubService.TitleMarker), ep.Name);
    Check("AUD4d series not marked", !series.Name.EndsWith(StubService.TitleMarker), series.Name);
    Check("AUD4d season not marked", !season.Name.EndsWith(StubService.TitleMarker), season.Name);
    Check("AUD4d registry lifecycle state unchanged", env.Reg.FindByItem(ep.Id.ToString())?.State == "stubbed", env.Reg.FindByItem(ep.Id.ToString())?.State ?? "null");
    Check("AUD4d repair counted the evidence conflict", r.Unresolved >= 1, "unresolved=" + r.Unresolved);
    CheckRepairMsg("AUD4d", r);
});
Test("AUD7b legacy episode record: renamed match still refused, exact-path restoration still works", () =>
{
    var (env, added, upd, _, oldPath, oldItem, data) = FulfilEnv("aud7path");
    Check("AUD7b archived", env.Svc.StubItemCore(oldItem).ok);
    var root = OnlyEntry(env.Reg).IdentityLibraryRoot;
    var realOp = OnlyEntry(env.Reg).OpId;
    var epEntry = new StubEntry
    {
        ItemId = oldItem.Id.ToString(), Title = "E01", Path = oldPath, Kind = "episode", State = "stubbed",
        OpId = realOp, IdentitySeriesPuk = "tt9-lib9", IdentitySeason = 1, IdentityEpisode = 1,
        IdentityEpisodeEnd = null, IdentityEpisodeRangeCaptured = false, // legacy: no range captured
        IdentityProviderIds = new Dictionary<string, string> { ["Tmdb"] = "555" },
        IdentityLibraryRoot = root, StubbedAt = DateTime.UtcNow.ToString("o")
    };
    env.Reg.Remove(oldItem.Id.ToString()); env.Reg.Put(epEntry); env.Reg.Save();
    // renamed replacement: AUD7's stricter identity matching still refuses it for the legacy record...
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var single = new FakeEpisode(); single.Id = Guid.NewGuid(); single.Name = "S01E01"; single.SeriesId = Guid.NewGuid(); single.SeriesName = "Show";
    single.ParentIndexNumber = 1; single.IndexNumber = 1; single.IndexNumberEnd = null; single.SeriesPresentationUniqueKey = "tt9-lib9";
    single.DateCreated = DateTime.UtcNow.AddSeconds(1);
    single.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "555" };
    single.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    added?.Invoke(null, new ItemChangeEventArgs { Item = single });
    Check("AUD7b renamed legacy match refused", env.Reg.Snapshot().Count == 1, "count=" + env.Reg.Snapshot().Count);
    // ...but exact-path restoration is file-evidence based, NEVER identity matching: a
    // definitely real file back at the recorded path restores the legacy record on the event.
    File.Delete(oldPath);
    BigFile(oldPath, 400000);
    oldItem.Name = "E01" + StubService.TitleMarker;
    upd?.Invoke(null, new ItemChangeEventArgs { Item = oldItem });
    Check("AUD7b exact-path restoration works on legacy record", env.Reg.FindByItem(oldItem.Id.ToString())?.State == "restored", env.Reg.FindByItem(oldItem.Id.ToString())?.State);
    Check("AUD7b restored item markers stripped", oldItem.Name == "E01", oldItem.Name);
});
Test("AS1 auto-archive age gate requires an established completed-watch date (release blocker)", () =>
{
    var alice = HU.NewUser("alice");
    var bob = HU.NewUser("bob");
    object Ud(User u, bool played, DateTime? lastPlayed)
    {
        var o = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(HU.UserDataT);
        HU.UserDataT.GetProperty("Played")?.SetValue(o, played);
        if (lastPlayed != null) HU.UserDataT.GetProperty("LastPlayedDate")?.SetValue(o, lastPlayed.Value);
        return o;
    }
    (bool stubbed, int entries) RunEnv(string tag, Func<User, object> udFor)
    {
        var data = Path.Combine(tmpRoot, tag + "-" + Guid.NewGuid().ToString("N"));
        var pth = BigFile(Path.Combine(data, "M.mkv"), 400000);
        var mv = MovieFile(pth, "M");
        var ud = (IUserDataManager)MakeProxy(typeof(IUserDataManager), (m, a) => m.Name != "GetUserData" ? null : udFor((User)a[0]));
        var env = MakeEnv(item: mv, data: data, cfg: c => c.AutoStubDaysOld = 30,
            userOverride: (m, a) =>
            {
                if (m.Name == "GetUsers") return new List<User> { alice, bob };
                if (m.Name == "GetUserById" && a[0] is Guid g) return g == alice.Id ? alice : bob;
                return null;
            },
            svcFactory: (lib, _, users, reg, sess, log) => new StubService(lib, ud, users, reg, sess, log));
        env.Svc.AutoStubAsync(new Progress<double>(), System.Threading.CancellationToken.None).GetAwaiter().GetResult();
        return (StubFormat.Inspect(pth).IsConfirmedStub, env.Reg.Snapshot().Count);
    }
    // blocker scenario: alice watched with NO recorded playback date; bob started 60 days
    // ago and never finished. No established completed-watch date => never auto-archived.
    var a = RunEnv("as1a", u => u.Id == alice.Id ? Ud(u, true, null) : Ud(u, false, DateTime.UtcNow.AddDays(-60)));
    Check("AS1 no completed-watch date => original preserved", !a.stubbed && a.entries == 0, "stub=" + a.stubbed + " entries=" + a.entries);
    // control: established OLD completed watch + an older unfinished session => archives.
    var b = RunEnv("as1b", u => u.Id == alice.Id ? Ud(u, true, DateTime.UtcNow.AddDays(-45)) : Ud(u, false, DateTime.UtcNow.AddDays(-60)));
    Check("AS1 established old completed watch archives", b.stubbed && b.entries == 1, "stub=" + b.stubbed + " entries=" + b.entries);
});
Test("TAG1 failed tag persist + restore before retry leaves no archived tag on restored media", () =>
{
    var data = Path.Combine(tmpRoot, "tag1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "M.mkv"), 400000));
    var env = MakeEnv(item: item, data: data, persistResult: false); // every metadata persist fails
    env.Svc.StubItemCoreForUser(item, Initiator.FromUser(env.User.Id.ToString()));
    Check("TAG1 tag present in memory after failed apply", item.Tags != null && item.Tags.Any(t => string.Equals(t, StubService.ArchiveTag, StringComparison.Ordinal)), string.Join(",", item.Tags ?? Array.Empty<string>()));
    // restoration lands BEFORE any retry could record ownership
    env.Reg.Mutate(item.Id.ToString(), e => e.State = "restored");
    env.Reg.Save();
    env.Svc.RepairIndicators(); // restored entry -> StripMarkers
    Check("TAG1 no archived tag on restored media", item.Tags == null || !item.Tags.Any(t => string.Equals(t, StubService.ArchiveTag, StringComparison.Ordinal)), string.Join(",", item.Tags ?? Array.Empty<string>()));
});
Test("TAG2 user replaces tags after failed apply: repair never claims them, restore keeps both", () =>
{
    var data = Path.Combine(tmpRoot, "tag2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var item = MovieFile(BigFile(Path.Combine(data, "M.mkv"), 400000));
    var env = MakeEnv(item: item, data: data, persistResult: true);
    env.Svc.StubItemCoreForUser(item, Initiator.FromUser(env.User.Id.ToString()));
    // force the failed-apply precondition: tag missing in metadata, ownership not recorded
    item.Tags = Array.Empty<string>();
    env.Reg.Mutate(item.Id.ToString(), e => { e.TagAdded = false; e.ApplyPending = false; e.MarkersPending = false; });
    env.Reg.Save();
    // apply adds the tag in memory (array A) but the persist fails -> no ownership yet
    TestStubService.PersistPinned = false;
    env.Svc.RepairIndicators();
    // before any retry, the user REPLACES the tag array with their own Archived + Favorite
    item.Tags = new[] { "Archived", "Favorite" };
    // successful repair: the pending array is stale (identity mismatch) -> never claim the user's tags
    TestStubService.PersistPinned = true;
    env.Svc.RepairIndicators();
    var ent = env.Reg.FindByItem(item.Id.ToString());
    Check("TAG2 successful repair does not record TagAdded for a replaced array", ent != null && !ent.TagAdded, ent == null ? "null" : "TagAdded=" + ent.TagAdded);
    // restore: both user tags must survive the strip
    env.Reg.Mutate(item.Id.ToString(), e => { e.State = "restored"; e.ApplyPending = false; e.MarkersPending = false; });
    env.Reg.Save();
    env.Svc.RepairIndicators();
    Check("TAG2 user Archived tag survives restore/strip", item.Tags != null && item.Tags.Any(t => string.Equals(t, "Archived", StringComparison.OrdinalIgnoreCase)), item.Tags == null ? "null" : string.Join(",", item.Tags));
    Check("TAG2 user Favorite tag survives restore/strip", item.Tags != null && item.Tags.Any(t => string.Equals(t, "Favorite", StringComparison.OrdinalIgnoreCase)), item.Tags == null ? "null" : string.Join(",", item.Tags));
});
// ============ final independent-audit round (86b0824): SESS1/JRNL1/JRNL2/ROLL1/QUAR1/CENS1/EXCL1 ============
Test("SESS1 IsPlayingNow sees real user sessions (dead-guard regression)", () =>
{
    // Replicates REAL Jellyfin SessionManager.GetSessions filtering (v12.4): with
    // isApiKey=false and an empty requested user the caller is non-admin, so only
    // sessions of the requested (empty) user survive - every REAL session is
    // filtered out. isApiKey=true takes the trusted branch: no user filtering.
    var playingUser = Guid.NewGuid();
    var env0 = MakeEnv();
    var item = MovieFile(BigFile(Path.Combine(env0.Data, "s1.mkv"), 300000));
    var live = new List<MediaBrowser.Model.Dto.SessionInfoDto>
    {
        new MediaBrowser.Model.Dto.SessionInfoDto { UserId = playingUser, DeviceId = "dev1", NowPlayingItem = new MediaBrowser.Model.Dto.BaseItemDto { Id = item.Id } }
    };
    List<MediaBrowser.Model.Dto.SessionInfoDto> RealFilter(Guid req, bool isApiKey) =>
        isApiKey ? live : live.Where(s => s.UserId == Guid.Empty || s.UserId == req).ToList();
    var env = MakeEnv(item: item, sessOverride: (m, a) => m.Name == "GetSessions" ? RealFilter((Guid)a[0], a.Length > 4 && a[4] is bool b && b) : null);
    Check("SESS1 control: session survives owner-scoped query", RealFilter(playingUser, false).Count == 1, "fake not faithful");
    Check("SESS1 IsPlayingNow true while a real user session plays", env.Svc.IsPlayingNow(item), "guard blind: real session filtered out");
});
Test("JRNL1 conclusive absence resolves the journal record; stubbing entry never wedges", () =>
{
    // Variant A: commit-save failed, then the stub file vanishes before restart.
    // VerifiedMissing is CONCLUSIVE absence: Reconcile must abort cleanly (record
    // resolved, stubbing entry dropped) - deferring it forever dead-ends the pair
    // because branch 2 keeps the entry while the journal references its OpId.
    var data = Path.Combine(tmpRoot, "jrnl1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "M.mkv");
    var item = MovieFile(BigFile(pth, 400000), "M");
    var reg = new FailAfterSave(data) { FailFrom = 2 }; // pre-swap intent save OK, COMMIT save fails
    var env = MakeEnv(item: item, data: data, reg: reg);
    var (ok, msg) = env.Svc.StubItemCoreForUser(item, Initiator.ApiKey);
    Check("JRNL1 archive reported persist-pending", ok && StubService.IsPersistPending(msg), msg ?? "null");
    File.Delete(pth); // stub vanishes (OS delete / storage loss) before any restart
    var reg2 = new StubRegistry(data); // disk still says "stubbing"
    var env2 = MakeEnv(item: item, data: data, reg: reg2); // restart: Reconcile
    Check("JRNL1 entry not stuck in stubbing", reg2.FindByItem(item.Id.ToString()) == null, reg2.FindByItem(item.Id.ToString())?.State ?? "null");
    Check("JRNL1 journal record resolved", StubJournal.Load(data).Count == 0, "count=" + StubJournal.Load(data).Count);
    // Variant B: commit-save failed, user purges before restart (purge removes the
    // stub file) - the record must resolve on restart, not linger as log noise.
    var dataB = Path.Combine(tmpRoot, "jrnl1b-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dataB);
    var pthB = Path.Combine(dataB, "M.mkv");
    var itemB = MovieFile(BigFile(pthB, 400000), "M");
    var regB = new FailAfterSave(dataB) { FailFrom = 2 };
    var envB = MakeEnv(item: itemB, data: dataB, reg: regB);
    var (okB, msgB) = envB.Svc.StubItemCoreForUser(itemB, Initiator.ApiKey);
    Check("JRNL1B archive reported persist-pending", okB && StubService.IsPersistPending(msgB), msgB ?? "null");
    regB.FailFrom = int.MaxValue;
    var (pok, pmsg) = envB.Svc.PurgeItem(itemB.Id.ToString());
    Check("JRNL1B purge ok", pok, pmsg ?? "null");
    var reg2B = new StubRegistry(dataB);
    var env2B = MakeEnv(item: itemB, data: dataB, reg: reg2B); // restart: Reconcile
    Check("JRNL1B state deleted after restart", reg2B.FindByItem(itemB.Id.ToString())?.State == "deleted", reg2B.FindByItem(itemB.Id.ToString())?.State ?? "null");
    Check("JRNL1B journal record resolved (not deferred forever)", StubJournal.Load(dataB).Count == 0, "count=" + StubJournal.Load(dataB).Count);
});
Test("JRNL2 rebuild records the journaled Kind (episode stays episode)", () =>
{
    var data = Path.Combine(tmpRoot, "jrnl2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "v.mkv");
    WriteStub(pth, "opK");
    var id = Guid.NewGuid().ToString();
    StubJournal.Upsert(data, new JournalEntry { OpId = "opK", Phase = JournalPhase.Preparing, Action = "stub", ItemId = id, Path = pth, TempPath = pth + ".aod-opK.tmp", Kind = "episode", CreatedAt = DateTime.UtcNow.ToString("o") });
    var reg = new FailAfterSave(data) { FailFrom = 1 }; // the reconcile commit save fails
    var env = MakeEnv(item: null, data: data, reg: reg);
    var reg2 = new StubRegistry(data); // restart: disk never got the rebuild
    var env2 = MakeEnv(item: null, data: data, reg: reg2);
    Check("JRNL2 rebuilt after restart", reg2.FindByItem(id) != null && reg2.FindByItem(id).State == "stubbed", reg2.FindByItem(id)?.State ?? "null");
    Check("JRNL2 rebuilt Kind from journal (episode)", reg2.FindByItem(id)?.Kind == "episode", reg2.FindByItem(id)?.Kind ?? "null");
});
Test("ROLL1 stub-failure paths keep displaced records (tombstone + prior)", () =>
{
    var data = Path.Combine(tmpRoot, "roll1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(data, "M"));
    var pth = Path.Combine(data, "M", "M.mkv");
    BigFile(pth, 400000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data);
    // seed AFTER construction: the ctor's Reconcile would flip a tombstone whose file
    // reappeared (IsDefinitelyReal) to restored
    var otherId = Guid.NewGuid().ToString();
    PutEntry(env.Reg, otherId, pth, "deleted", "old-op");
    var priorId = item.Id.ToString();
    var prior = new StubEntry { ItemId = priorId, Path = Path.Combine(data, "M", "OldName.mkv"), State = "restored", Kind = "movie", Title = "Old", StubbedAt = DateTime.UtcNow.AddDays(-2).ToString("o") };
    env.Reg.Put(prior); env.Reg.Save();
    Check("ROLL1 preconditions", env.Reg.FindByItem(otherId) != null && env.Reg.FindByItem(priorId) != null);
    // Block the destructive step in a platform-dependent way; both land in the RG1
    // rollback inside StubItemCore. Windows: an open handle whose share excludes
    // Delete makes the swap fail. POSIX rename IGNORES open handles, so Linux makes
    // the media directory read-only and fails the STAGING write instead.
    var mediaDir = Path.Combine(data, "M");
    if (OperatingSystem.IsWindows())
    {
        using (var blocker = new FileStream(pth, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Write))
        {
            var (ok, msg) = env.Svc.StubItemCoreForUser(item, Initiator.FromUser(env.User.Id.ToString()));
            Check("ROLL1 swap failed honestly", !ok && msg.Contains("swap failed"), msg ?? "null");
        }
    }
    else
    {
        File.SetUnixFileMode(mediaDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var (ok, msg) = env.Svc.StubItemCoreForUser(item, Initiator.FromUser(env.User.Id.ToString()));
            Check("ROLL1 staging failed honestly", !ok && msg.Contains("prepare stub"), msg ?? "null");
        }
        finally { File.SetUnixFileMode(mediaDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }
    Check("ROLL1 original untouched", File.Exists(pth) && new FileInfo(pth).Length == 400000 && !StubFormat.Inspect(pth).IsConfirmedStub);
    var tomb = env.Reg.FindByItem(otherId);
    var own = env.Reg.FindByItem(priorId);
    Check("ROLL1 other item's tombstone preserved", tomb != null && tomb.State == "deleted", tomb == null ? "GONE" : tomb.State);
    Check("ROLL1 own prior record preserved", own != null && own.State == "restored", own == null ? "GONE" : own.State);
    var disk = System.IO.File.ReadAllText(Path.Combine(data, "registry.json"));
    Check("ROLL1 tombstone NOT lost on disk", disk.Contains(otherId), "tombstone missing from registry.json");
    Check("ROLL1 prior record NOT lost on disk", disk.Contains(priorId), "prior record missing from registry.json");
});
Test("QUAR1 quarantine lockout survives marker-write failure across restart", () =>
{
    var data = Path.Combine(tmpRoot, "quar1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    File.WriteAllText(Path.Combine(data, "registry.json"), "{ this is not json !!!");
    Directory.CreateDirectory(Path.Combine(data, "registry.corruption.lock")); // blocks the marker write
    var reg = new StubRegistry(data);
    Check("QUAR1 first run locked (in-memory)", reg.CorruptionDetected, "flag=" + reg.CorruptionDetected);
    Check("QUAR1 corrupt file preserved", Directory.GetFiles(data, "registry.json.corrupt-*").Length == 1, string.Join(",", Directory.GetFiles(data)));
    var reg2 = new StubRegistry(data); // restart: the marker write had failed
    Check("QUAR1 restart still locked out (derived from quarantine copy)", reg2.CorruptionDetected, "flag=" + reg2.CorruptionDetected);
    var pth = BigFile(Path.Combine(data, "v.mkv"), 100000);
    var item = MovieFile(pth);
    var env = MakeEnv(item: item, data: data, reg: reg2);
    var r = env.Svc.StubItemCore(item);
    Check("QUAR1 archive refused while locked out", !r.ok, r.message ?? "null");
});
Test("CENS1 repair census counts every fulfillable archived state", () =>
{
    var data = Path.Combine(tmpRoot, "cens1-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show"; series.Path = showDir;
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir; season.ParentId = series.Id; season.SeriesId = series.Id;
    var ep1 = new FakeEpisode(); ep1.Id = Guid.NewGuid(); ep1.Name = "E1"; ep1.SeriesId = series.Id; ep1.ParentId = season.Id; ep1.Path = Path.Combine(showDir, "S01E01.mkv");
    var ep2 = new FakeEpisode(); ep2.Id = Guid.NewGuid(); ep2.Name = "E2"; ep2.SeriesId = series.Id; ep2.ParentId = season.Id; ep2.Path = Path.Combine(showDir, "S01E02.mkv");
    var ep3 = new FakeEpisode(); ep3.Id = Guid.NewGuid(); ep3.Name = "E3"; ep3.SeriesId = series.Id; ep3.ParentId = season.Id; ep3.Path = Path.Combine(showDir, "S01E03.mkv");
    WriteStub(ep1.Path, "op-c1");   // stubbed: fulfillable
    BigFile(ep3.Path, 300000);      // real media, no entry: not archived
    // ep2: entry "missing", no file at the path - fulfillable, stays missing
    var children = new List<BaseItem> { series, season, ep1, ep2, ep3 };
    var env = MakeEnv(item: ep1, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    PutEntry(env.Reg, ep1.Id.ToString(), ep1.Path, "stubbed", "op-c1");
    PutEntry(env.Reg, ep2.Id.ToString(), ep2.Path, "missing", "op-c2");
    DiagnosticsLog.Clear();
    env.Svc.RepairIndicators();
    var msg = DiagnosticsLog.Snapshot().FirstOrDefault(x => x.Code == "repair-partial")?.Message ?? "";
    Check("CENS1 census counts stubbed+missing (2/3)", msg.Contains("2/3"), msg.Length == 0 ? "no repair-partial recorded" : msg);
});
Test("EXCL1 candidate listing honors excluded paths", () =>
{
    var data = Path.Combine(tmpRoot, "excl1-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "M.mkv"), 300000);
    var item = MovieFile(pth, "M");
    var env = MakeEnv(item: item, data: data, cfg: c => c.ExcludedPaths = data);
    var cands = env.Svc.GetCandidates(true);
    Check("EXCL1 excluded path not listed", !cands.Any(c => c.Path == pth), "list=" + string.Join(",", cands.Select(c => c.Path)));
    var env2 = MakeEnv(item: item, data: data);
    Check("EXCL1 control: listed when not excluded", env2.Svc.GetCandidates(true).Any(c => c.Path == pth), "not listed");
});
// ============ audit round 2 (3753772): A2-1 container cascade action-time descendant recheck ============
Test("A2-1 container cascade: media reappearing before the action keeps the entry (audit A2-1, service level)", () =>
{
    var data = Path.Combine(tmpRoot, "a21-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var children = new List<BaseItem> { e1 };
    var deletes = new List<BaseItem>();
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    // Archive + purge the ONLY child: the container batch is fully clean and every
    // descendant is CONFIRMED absent - the exact state the clean branch acts on.
    var (aok, amsg) = env.Svc.StubItemCoreForUser(e1, Initiator.FromUser(env.User.Id.ToString()));
    Check("A2-1 precondition: child archived", aok, amsg ?? "null");
    var (pok, pmsg) = env.Svc.PurgeItemForUser(e1.Id.ToString(), Initiator.FromUser(env.User.Id.ToString()));
    Check("A2-1 precondition: child purged (tombstoned, file gone)", pok && !File.Exists(e1.Path), pmsg ?? "null");
    Check("A2-1 precondition: descendant guard passes (all confirmed absent)", !env.Svc.HasRestoredDescendant(season), "guard");
    // RACE: a provider import / manual drop lands AFTER the guard - the action-time
    // check inside RemoveEntryOnly must catch it. The own-path probe is vacuous for
    // a container (a directory): FileProbe answers VerifiedMissing for any folder.
    BigFile(e1.Path, 400000);
    var removed = env.Svc.RemoveEntryOnly(season);
    Check("A2-1 entry kept while descendant media present at action time", !removed && deletes.Count == 0, "removed=" + removed + " deletes=" + deletes.Count);
    Check("A2-1 reappeared media untouched", File.Exists(e1.Path) && new FileInfo(e1.Path).Length == 400000, "file");
});
Test("A2-1b container cascade: uncertain descendant storage fails closed at action time", () =>
{
    var data = Path.Combine(tmpRoot, "a21b-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = Path.Combine(showDir, "S01E01.mkv");
    BigFile(e1.Path, 400000);
    var children = new List<BaseItem> { e1 };
    var deletes = new List<BaseItem>();
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var (aok, amsg) = env.Svc.StubItemCoreForUser(e1, Initiator.FromUser(env.User.Id.ToString()));
    Check("A2-1b precondition: child archived", aok, amsg ?? "null");
    File.Delete(e1.Path); // stub removed since: child CONFIRMED absent on disk ...
    // ... but storage now answers UNCERTAIN (offline volume / access denied / IO blip):
    // the action-time descendant check must fail CLOSED - entry kept, no DeleteItem.
    var prevSeam = ArchiveFileProbe.TestSeam;
    ArchiveFileProbe.TestSeam = p => p == e1.Path ? ArchiveFileState.Uncertain : ArchiveFileProbe.ProbeReal(p);
    try
    {
        var removed = env.Svc.RemoveEntryOnly(season);
        Check("A2-1b entry kept under uncertain descendant storage", !removed && deletes.Count == 0, "removed=" + removed + " deletes=" + deletes.Count);
    }
    finally { ArchiveFileProbe.TestSeam = prevSeam; }
});
Test("A2-1c container cascade: legitimate clean deletion still removes the entry, no filesystem action", () =>
{
    var data = Path.Combine(tmpRoot, "a21c-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = Path.Combine(showDir, "S01E01.mkv"); // never created: confirmed absent
    var children = new List<BaseItem> { e1 };
    var deletes = new List<BaseItem>(); var delOpts = new List<DeleteOptions>();
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); delOpts.Add((DeleteOptions)a[1]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    // Every descendant CONFIRMED absent: the clean deletion must proceed - the
    // action-time check must NOT over-block (control; green before AND after).
    var removed = env.Svc.RemoveEntryOnly(season);
    Check("A2-1c clean container deletion proceeds", removed && deletes.Count == 1 && deletes[0].Id == season.Id, "removed=" + removed + " deletes=" + deletes.Count);
    Check("A2-1c entry-only (no file-location delete)", delOpts.Count == 1 && !delOpts[0].DeleteFileLocation, "opts=" + delOpts.Count);
    Check("A2-1c container directory untouched (no filesystem operation)", Directory.Exists(showDir), "dir");
});
Test("A2-1d bulk caller: reappeared descendant media keeps the container entry and reports it (filter level)", () =>
{
    var data = Path.Combine(tmpRoot, "a21d-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir;
    var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
    e1.Path = BigFile(Path.Combine(showDir, "S01E01.mkv"), 400000);
    var children = new List<BaseItem> { e1 };
    bool racePhase = false;
    var deletes = new List<BaseItem>();
    var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetItemList")
        {
            // RACE injection: during the clean branch's descendant enumeration (the only
            // enumeration where the stub file is absent) the media reappears.
            if (racePhase && !File.Exists(e1.Path)) BigFile(e1.Path, 400000);
            return children;
        }
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == season.Id ? (object)season : children.FirstOrDefault(c => c.Id == g)) : null;
        if (m.Name == "DeleteItem") { deletes.Add((BaseItem)a[0]); return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        return null;
    });
    var h1 = MakeHttpContext(env.Svc, "/Items/" + season.Id, "DELETE", userId: env.User.Id);
    var r1 = RunFilterDelete(env.Svc, h1, "DELETE");
    Check("A2-1d first delete archived the episode", r1.Status == 204 && StubFormat.Inspect(e1.Path).IsConfirmedStub && deletes.Count == 0, "st=" + r1.Status);
    racePhase = true;
    var h2 = MakeHttpContext(env.Svc, "/Items/", "DELETE", season.Id.ToString(), userId: env.User.Id);
    var r2 = RunFilterDelete(env.Svc, h2, "DELETE");
    Check("A2-1d no container entry delete while descendant media present", deletes.Count == 0, "deletes=" + deletes.Count);
    Check("A2-1d reappeared media untouched + tombstone kept", File.Exists(e1.Path) && new FileInfo(e1.Path).Length == 400000 && EntryState(env.Reg, e1.Path) == "deleted", "file/tomb");
    var report = (r2.Result as Microsoft.AspNetCore.Mvc.ObjectResult)?.Value?.ToString() ?? "";
    Check("A2-1d report says media reappeared", report.Contains("media reappeared"), "report=" + report);
});
Test("RPE1 repair requires our own stub evidence: ambiguous or foreign files never mark leaf or containers", () =>
{
    // leaf: ambiguous file at the recorded path
    var data = Path.Combine(tmpRoot, "rpe1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "M.mkv");
    File.WriteAllBytes(pth, new byte[1000]); // small unsigned = ambiguous
    var item = MovieFile(pth, "M");
    var env = MakeEnv(item: item, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return new List<BaseItem> { item };
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && g == item.Id ? item : null;
        return null;
    });
    PutEntry(env.Reg, item.Id.ToString(), pth, "stubbed", "op-rpe1");
    var r = env.Svc.RepairIndicators();
    Check("RPE1 ambiguous file not marked", !item.Name.EndsWith(StubService.TitleMarker), item.Name);
    Check("RPE1 ambiguous counted unresolved", r.Unresolved >= 1, "unresolved=" + r.Unresolved);
    CheckRepairMsg("RPE1", r);

    // leaf: a stub belonging to ANOTHER operation
    var data2 = Path.Combine(tmpRoot, "rpe1f-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data2);
    var pth2 = Path.Combine(data2, "F.mkv"); WriteStub(pth2, "op-FOREIGN");
    var item2 = MovieFile(pth2, "F");
    var env2 = MakeEnv(item: item2, data: data2, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data2);
        if (m.Name == "GetItemList") return new List<BaseItem> { item2 };
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g && g == item2.Id ? item2 : null;
        return null;
    });
    PutEntry(env2.Reg, item2.Id.ToString(), pth2, "stubbed", "op-mine");
    env2.Svc.RepairIndicators();
    Check("RPE1 foreign-op stub not marked", !item2.Name.EndsWith(StubService.TitleMarker), item2.Name);

    // container: an ambiguous episode keeps series/season unmarked
    var data3 = Path.Combine(tmpRoot, "rpe1c-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data3, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show"; series.Path = Path.Combine(data3, "Show");
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir; season.ParentId = series.Id; season.SeriesId = series.Id;
    var ep = new FakeEpisode(); ep.Id = Guid.NewGuid(); ep.Name = "E1"; ep.SeriesId = series.Id; ep.ParentId = season.Id;
    ep.Path = Path.Combine(showDir, "S01E01.mkv");
    File.WriteAllBytes(ep.Path, new byte[1000]); // ambiguous
    var children = new List<BaseItem> { series, season, ep };
    var env3 = MakeEnv(item: ep, data: data3, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data3);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    PutEntry(env3.Reg, ep.Id.ToString(), ep.Path, "stubbed", "op-rpe1c");
    env3.Svc.RepairIndicators();
    Check("RPE1 ambiguous episode: series not marked", !series.Name.EndsWith(StubService.TitleMarker), series.Name);
    Check("RPE1 ambiguous episode: season not marked", !season.Name.EndsWith(StubService.TitleMarker), season.Name);
});
Test("RPO1 damaged modern stub without op-id never promotes missing (legacy still promotes)", () =>
{
    var data = Path.Combine(tmpRoot, "rpo1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "x.mkv");
    File.WriteAllText(pth, StubFormat.MagicPrefix + "\n"); // modern confirmed header, NO op-id
    var reg = new StubRegistry(data);
    PutEntry(reg, Guid.NewGuid().ToString(), pth, "missing", "op-rpo1");
    var env = MakeEnv(item: null, data: data, reg: reg);
    Check("RPO1 stays missing (damaged modern header proves nothing)", EntryState(reg, pth) == "missing", EntryState(reg, pth) ?? "null");

    // control: a LEGACY placeholder (no op-id by design) still promotes - AUD5 compat kept
    var data2 = Path.Combine(tmpRoot, "rpo1l-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data2);
    var pth2 = Path.Combine(data2, "y.mkv");
    File.WriteAllText(pth2, StubFormat.LegacyMagic);
    var reg2 = new StubRegistry(data2);
    PutEntry(reg2, Guid.NewGuid().ToString(), pth2, "missing", "op-rpo1l");
    var env2 = MakeEnv(item: null, data: data2, reg: reg2);
    Check("RPO1 legacy placeholder still promotes", EntryState(reg2, pth2) == "stubbed", EntryState(reg2, pth2) ?? "null");
});
Test("RPH1 strip persist failure is not counted as repaired (honest cleanup)", () =>
{
    var data = Path.Combine(tmpRoot, "rph1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "M.mkv");
    WriteStub(pth, "op-rph1");
    var item = MovieFile(pth, "M");
    var env = MakeEnv(item: item, data: data, persistResult: false); // every metadata persist fails
    PutEntry(env.Reg, item.Id.ToString(), pth, "restored", "op-rph1");
    item.Name = "M" + StubService.TitleMarker;
    var r = env.Svc.RepairIndicators();
    Check("RPH1 rejected strip persist NOT counted as repaired", r.Repaired == 0, "repaired=" + r.Repaired);
    CheckRepairMsg("RPH1", r);
    Check("RPH1 the attempt still ran in memory (pending retry stands)", item.Name == "M", item.Name);
});
Test("RPC1 repair visits parent containers when all archived episodes went missing", () =>
{
    var data = Path.Combine(tmpRoot, "rpc1-" + Guid.NewGuid().ToString("N"));
    var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
    var series = new FakeSeries(); series.Id = Guid.NewGuid(); series.Name = "Show"; series.Path = Path.Combine(data, "Show");
    var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 1"; season.Path = showDir; season.ParentId = series.Id; season.SeriesId = series.Id;
    var ep = new FakeEpisode(); ep.Id = Guid.NewGuid(); ep.Name = "E1"; ep.SeriesId = series.Id; ep.ParentId = season.Id;
    ep.Path = Path.Combine(showDir, "S01E01.mkv"); // no file: every placeholder is gone
    var children = new List<BaseItem> { series, season, ep };
    var env = MakeEnv(item: ep, data: data, libOverride: (m, a) =>
    {
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return children;
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(x => x.Id == g) : null;
        return null;
    });
    PutEntry(env.Reg, ep.Id.ToString(), ep.Path, "missing", "op-rpc1");
    env.Svc.RepairIndicators();
    Check("RPC1 series visited and marked (missing episodes are still archive records)", series.Name.EndsWith(StubService.TitleMarker), series.Name);
    Check("RPC1 season visited and marked", season.Name.EndsWith(StubService.TitleMarker), season.Name);
});
Test("FF6 movie identity guards: shared-key requirement, conflicts, foreign library root", () =>
{
    var (env, added, _, _, oldPath, oldItem, data) = FulfilEnv("ff6");
    Check("FF6 archived", env.Svc.StubItemCore(oldItem).ok);
    var root = OnlyEntry(env.Reg).IdentityLibraryRoot; // the entry's captured library root
    File.Delete(oldPath);
    // entry gains a second provider key; replacements must share a key WITHOUT conflicting
    env.Reg.Mutate(oldItem.Id.ToString(), e => e.IdentityProviderIds["Imdb"] = "tt9");
    env.Reg.Save();
    var noShared = Replacement(data, "Unrelated.mkv", tmdb: null);
    noShared.ProviderIds = new Dictionary<string, string> { ["Tvdb"] = "1" }; // no shared key at all
    added?.Invoke(null, new ItemChangeEventArgs { Item = noShared });
    Check("FF6 no shared provider key: kept", env.Reg.Snapshot().Count == 1);
    var conflict = Replacement(data, "Conflict.mkv");
    conflict.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "77", ["Imdb"] = "tt8" }; // Imdb conflicts
    added?.Invoke(null, new ItemChangeEventArgs { Item = conflict });
    Check("FF6 conflicting provider id: kept", env.Reg.Snapshot().Count == 1);
    env.Reg.Mutate(oldItem.Id.ToString(), e => e.IdentityLibraryRoot = "z:\\nonexistent-library-root");
    env.Reg.Save();
    added?.Invoke(null, new ItemChangeEventArgs { Item = Replacement(data, "Foreign.mkv") });
    Check("FF6 different library root: kept", env.Reg.Snapshot().Count == 1);
    env.Reg.Mutate(oldItem.Id.ToString(), e => e.IdentityLibraryRoot = root);
    env.Reg.Save();
    added?.Invoke(null, new ItemChangeEventArgs { Item = Replacement(data, "Same Root.mkv") });
    Check("FF6 matching library root + shared key retires", env.Reg.Snapshot().Count == 0);
});

Test("FF7 grouped multi-version sibling (shared presentation key) is never treated as a replacement", () =>
{
    var (env, added, _, _, oldPath, oldItem, data) = FulfilEnv("ff7");
    Check("FF7 archived", env.Svc.StubItemCore(oldItem).ok);
    File.Delete(oldPath); // stub item itself is gone from the library view? No - GetItemById still returns it (stale item)
    var rep = Replacement(data, "Twin.mkv");
    oldItem.PresentationUniqueKey = "puk-shared";
    rep.PresentationUniqueKey = "puk-shared";
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("FF7 version sibling: record kept", env.Reg.Snapshot().Count == 1);
    // and the same without the shared key fulfills (the guard is the sibling, not the identity)
    rep.PresentationUniqueKey = "puk-other";
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("FF7 non-sibling replacement fulfills", env.Reg.Snapshot().Count == 0);
});

Test("FF7b Case B with a version-folded sibling: a verified stub at the recorded path still fulfils (Jellyfin folds same-episode files into one version group on its own)", () =>
{
    var (env, added, _, deletes, oldPath, oldItem, data) = FulfilEnv("ff7b");
    Check("FF7b archived", env.Svc.StubItemCore(oldItem).ok);
    Check("FF7b stub file in place", File.Exists(oldPath) && StubFormat.Inspect(oldPath).IsConfirmedStub);
    // Jellyfin's own version folding: old (stub) item and replacement share a presentation key.
    oldItem.PresentationUniqueKey = "puk-folded";
    var rep = Replacement(data, "Folded.mkv");
    rep.PresentationUniqueKey = "puk-folded";
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("FF7b verified-stub sibling fulfills (record retired)", env.Reg.Snapshot().Count == 0,
        string.Join(",", env.Reg.Snapshot().Select(x => x.State + ":" + x.Title)));
    Check("FF7b stub file removed", !File.Exists(oldPath));
    Check("FF7b stale item removed entry-only", deletes.Count == 1 && ReferenceEquals(deletes[0].item, oldItem));
    Check("FF7b replacement untouched", File.Exists(rep.Path) && new FileInfo(rep.Path).Length == 500000);
});

Test("FF7c a pre-existing alternate copy (created before the archive) never retires an intentional record", () =>
{
    var (env, added, _, _, oldPath, oldItem, data) = FulfilEnv("ff7c");
    Check("FF7c archived", env.Svc.StubItemCore(oldItem).ok);
    // The alternate copy already existed when the title was archived (back-dated creation).
    var rep = Replacement(data, "Preexisting.mkv");
    rep.DateCreated = DateTime.UtcNow.AddMinutes(-5);
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("FF7c pre-existing copy: record kept", env.Reg.Snapshot().Count == 1,
        string.Join(",", env.Reg.Snapshot().Select(x => x.State + ":" + x.Title)));
    Check("FF7c pre-existing copy: stub file kept", File.Exists(oldPath) && StubFormat.Inspect(oldPath).IsConfirmedStub);
    Check("FF7c pre-existing copy: replacement untouched", File.Exists(rep.Path) && new FileInfo(rep.Path).Length == 500000);
    // The guard is the DATE, not the identity: a replacement created after the archive still fulfills.
    var rep2 = Replacement(data, "After.mkv");
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep2 });
    Check("FF7c post-archive replacement fulfills", env.Reg.Snapshot().Count == 0);
});

Test("FF8 identity-less legacy records, deleted (intentional) records and non-fulfillable states are untouched", () =>
{
    var (env, added, _, _, oldPath, oldItem, data) = FulfilEnv("ff8");
    Check("FF8 archived", env.Svc.StubItemCore(oldItem).ok);
    var root = OnlyEntry(env.Reg).IdentityLibraryRoot; // the entry's captured library root
    // legacy record: no identity fields at all (replace the captured entry)
    env.Reg.Remove(oldItem.Id.ToString());
    env.Reg.Put(new StubEntry { ItemId = oldItem.Id.ToString(), Title = "Legacy", Path = oldPath, Kind = "movie", State = "stubbed", OpId = "opFF8", StubbedAt = DateTime.UtcNow.ToString("o") });
    env.Reg.Save();
    File.Delete(oldPath);
    added?.Invoke(null, new ItemChangeEventArgs { Item = Replacement(data, "R1.mkv") });
    Check("FF8 legacy record (no identity): untouched", env.Reg.Snapshot().Count == 1 && env.Reg.Snapshot()[0].State == "stubbed");
    // deleted (intentional purge tombstone) with full identity - the STATE guard must hold
    env.Reg.Mutate(oldItem.Id.ToString(), e => { e.State = "deleted"; e.IdentityProviderIds = new Dictionary<string, string> { ["Tmdb"] = "77" }; e.IdentityLibraryRoot = root; });
    env.Reg.Save();
    added?.Invoke(null, new ItemChangeEventArgs { Item = Replacement(data, "R2.mkv") });
    Check("FF8 deleted tombstone: untouched", env.Reg.Snapshot().Count == 1 && env.Reg.Snapshot()[0].State == "deleted");
    // restored + stubbing + aborted with identity: untouched (state guards)
    foreach (var s in new[] { "restored", "stubbing", "aborted" })
    {
        env.Reg.Mutate(oldItem.Id.ToString(), e => { e.State = s; });
        env.Reg.Save();
        added?.Invoke(null, new ItemChangeEventArgs { Item = Replacement(data, "R3-" + s + ".mkv") });
        Check("FF8 state " + s + ": untouched", env.Reg.Snapshot().Count == 1 && env.Reg.Snapshot()[0].State == s);
    }
});

Test("FF9 ambiguous matches (two records, same identity) retire nothing", () =>
{
    var (env, added, _, _, oldPath, oldItem, data) = FulfilEnv("ff9");
    Check("FF9 archived", env.Svc.StubItemCore(oldItem).ok);
    var root = OnlyEntry(env.Reg).IdentityLibraryRoot; // the entry's captured library root
    File.Delete(oldPath);
    var second = oldItem.Id.ToString() + "-second";
    env.Reg.Put(new StubEntry { ItemId = second, Title = "Twin record", Path = Path.Combine(data, "Other.mkv"), Kind = "movie", State = "stubbed", OpId = "opFF9b", StubbedAt = DateTime.UtcNow.ToString("o"), IdentityProviderIds = new Dictionary<string, string> { ["Tmdb"] = "77" }, IdentityLibraryRoot = root });
    env.Reg.Save();
    Check("FF9 two records seeded", env.Reg.Snapshot().Count == 2);
    added?.Invoke(null, new ItemChangeEventArgs { Item = Replacement(data, "R.mkv") });
    Check("FF9 ambiguous: nothing retired", env.Reg.Snapshot().Count == 2);
});

Test("FF10 the replacement must be a DEFINITELY real file at a DIFFERENT path", () =>
{
    var (env, added, _, _, oldPath, oldItem, data) = FulfilEnv("ff10");
    Check("FF10 archived", env.Svc.StubItemCore(oldItem).ok);
    var root = OnlyEntry(env.Reg).IdentityLibraryRoot; // the entry's captured library root
    File.Delete(oldPath);
    env.Reg.Mutate(oldItem.Id.ToString(), e => { e.IdentityProviderIds = new Dictionary<string, string> { ["Tmdb"] = "77" }; e.IdentityLibraryRoot = root; });
    env.Reg.Save();
    // replacement file is itself a stub -> not a replacement
    var stubLike = Path.Combine(data, "Looks.mkv");
    File.WriteAllBytes(stubLike, StubFormat.Build("opX", "body"));
    var mStub = MovieFile(stubLike, "Looks");
    mStub.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "77" };
    added?.Invoke(null, new ItemChangeEventArgs { Item = mStub });
    Check("FF10 stub-shaped replacement: kept", env.Reg.Snapshot().Count == 1);
    // replacement AT the recorded path -> exact-path restoration domain, never fulfilled
    BigFile(oldPath, 500000);
    var mSame = MovieFile(oldPath, "Same path");
    mSame.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "77" };
    added?.Invoke(null, new ItemChangeEventArgs { Item = mSame });
    Check("FF10 same-path replacement: kept (exact-path flow owns it)", env.Reg.Snapshot().Count == 1);
});

Test("FF11 a real file back at the recorded path is the exact-path flow's business, not fulfilment", () =>
{
    var (env, added, _, _, oldPath, oldItem, data) = FulfilEnv("ff11");
    Check("FF11 archived", env.Svc.StubItemCore(oldItem).ok);
    env.Reg.Mutate(oldItem.Id.ToString(), e => { e.State = "missing"; e.IdentityProviderIds = new Dictionary<string, string> { ["Tmdb"] = "77" }; });
    env.Reg.Save();
    BigFile(oldPath, 500000); // real file restored AT the recorded path
    added?.Invoke(null, new ItemChangeEventArgs { Item = Replacement(data, "Elsewhere.mkv") });
    Check("FF11 exact-path restoration domain: record kept for the restore flow", env.Reg.Snapshot().Count == 1 && env.Reg.Snapshot()[0].State == "missing");
});

Test("FF12 identity snapshot survives the registry JSON round-trip (backward compatible: absent fields = null)", () =>
{
    var data = Path.Combine(tmpRoot, "ff12-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    reg.Put(new StubEntry { ItemId = Guid.NewGuid().ToString(), Title = "R", Path = "P", Kind = "episode", State = "stubbed", OpId = "o", IdentityProviderIds = new Dictionary<string, string> { ["Tmdb"] = "1" }, IdentityLibraryRoot = "R://x", IdentitySeriesPuk = "tt1-x", IdentitySeason = 2, IdentityEpisode = 3, IdentityEpisodeEnd = 4, IdentityEpisodeRangeCaptured = true });
    Check("FF12 save", reg.Save());
    var re = new StubRegistry(data);
    var e = re.Snapshot().Single();
    Check("FF12 round-trip", e.IdentityProviderIds != null && e.IdentityProviderIds["Tmdb"] == "1" && e.IdentityLibraryRoot == "R://x" && e.IdentitySeriesPuk == "tt1-x" && e.IdentitySeason == 2 && e.IdentityEpisode == 3 && e.IdentityEpisodeEnd == 4 && e.IdentityEpisodeRangeCaptured);
    // legacy record without the fields still deserializes (nulls)
    re.Put(new StubEntry { ItemId = Guid.NewGuid().ToString(), Title = "L", Path = "Q", Kind = "movie", State = "stubbed", OpId = "o2" });
    Check("FF12 legacy save", re.Save());
    var re2 = new StubRegistry(data);
    Check("FF12 legacy entry untouched by fulfilment schema", re2.Snapshot().Any(x => x.Title == "L" && x.IdentityProviderIds == null && x.IdentitySeriesPuk == null));
});

Test("FF13 discovery: legacy Users/{id}/Items/Latest route (jellyfin-web + Moonfin home rows) is filtered; generic Items untouched", () =>
{
    var data = Path.Combine(tmpRoot, "ff13-" + Guid.NewGuid().ToString("N"));
    var env = MakeEnv(item: null, data: data);
    var a = Guid.NewGuid();
    PutEntry(env.Reg, a.ToString(), Path.Combine(data, "a.mkv"), "stubbed", "opFF13");
    var dto = Dto(a, Jellyfin.Data.Enums.BaseItemKind.Series, "A");
    // The filter REPLACES the list value for filtered responses - read the RETURNED value.
    var legacy = new List<MediaBrowser.Model.Dto.BaseItemDto> { dto, Dto(Guid.NewGuid(), Jellyfin.Data.Enums.BaseItemKind.Series, "B") };
    var outL = RunDiscovery(env.Svc, "GET", "/Users/some-user/Items/Latest", legacy).GetAwaiter().GetResult();
    Check("FF13 legacy Latest route filtered (archived row dropped, sibling kept)",
        outL is List<MediaBrowser.Model.Dto.BaseItemDto> lo && lo.Count == 1 && lo[0].Id != a,
        outL is System.Collections.ICollection c ? "count=" + c.Count : outL?.GetType().Name);
    var modern = QR(dto);
    RunDiscovery(env.Svc, "GET", "/Items/Latest", modern).GetAwaiter().GetResult();
    Check("FF13 modern Latest route still filtered", modern.Items.Count == 0);
    var off = new List<MediaBrowser.Model.Dto.BaseItemDto> { dto };
    var outOff = RunDiscovery(env.Svc, "GET", "/Users/some-user/Items/Latest", off, c => c.HideArchivedFromSuggestions = false).GetAwaiter().GetResult();
    Check("FF13 setting off: legacy route passthrough", outOff is List<MediaBrowser.Model.Dto.BaseItemDto> oo && oo.Count == 1);
    var browse = new List<MediaBrowser.Model.Dto.BaseItemDto> { dto };
    var outB = RunDiscovery(env.Svc, "GET", "/Users/some-user/Items", browse).GetAwaiter().GetResult();
    Check("FF13 generic Items query untouched (manual date-added sorting preserved)", ReferenceEquals(outB, browse) && browse.Count == 1);
});

Test("FF14 synchronous ItemUpdated during fulfilment's DeleteItem (Jellyfin 13 version branch) must not recurse", () =>
{
    // Jellyfin 13's DeleteItem on a version-grouped item persists the remaining versions
    // synchronously (UpdateToRepositoryAsync(...).GetAwaiter().GetResult()) and raises
    // ItemUpdated INLINE on the same thread. A fulfilment re-entered from that event used
    // to call DeleteItem on the same still-active record before RetireRecord ran -
    // unbounded recursion, stack overflow (live-reproduced on 13.0.0: depth 424 in ~0.3 s,
    // WER 0xc00000fd). The thread-local guard must break the cycle at the first re-entry.
    // The fake re-fires the update from inside every DeleteItem (capped so a regression
    // fails the checks instead of crashing the runner).
    FakeMovie rep = null;
    EventHandler<ItemChangeEventArgs> updCap = null;
    int depth = 0, maxDepth = 0;
    var (env, added, upd, deletes, oldPath, oldItem, data) = FulfilEnv("ff14", onDeleted: _ =>
    {
        if (rep == null) return; // only the fulfilment's DeleteItem plays the version branch
        if (++depth > 20) throw new InvalidOperationException("synchronous re-entry depth exceeded - recursion guard regressed");
        try { maxDepth = Math.Max(maxDepth, depth); updCap?.Invoke(null, new ItemChangeEventArgs { Item = rep }); }
        finally { depth--; }
    });
    updCap = upd;
    Check("FF14 archived", env.Svc.StubItemCore(oldItem).ok);
    rep = Replacement(data, "SyncCallback.mkv");
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("FF14 exactly one DeleteItem (no recursion)", deletes.Count == 1, "deletes=" + deletes.Count);
    Check("FF14 re-entry suppressed at first callback", maxDepth <= 1, "maxDepth=" + maxDepth);
    Check("FF14 record retired once", env.Reg.Snapshot().Count == 0,
        string.Join(",", env.Reg.Snapshot().Select(x => x.State + ":" + x.Title)));
    Check("FF14 stub removed", !File.Exists(oldPath));
    Check("FF14 replacement untouched", File.Exists(rep.Path) && new FileInfo(rep.Path).Length == 500000);
});

Test("FF15 re-entry guard is cleared on every exit path - exception inside DeleteItem keeps the record, retry and later fulfilments still work (no permanent suppression)", () =>
{
    // (a) exception path: DeleteItem throws -> catch keeps the record, finally MUST clear
    // the thread-local guard. A retry (stub file already gone -> VerifiedMissing branch)
    // then has to fulfil normally, proving the guard did not leak out of the exception.
    bool first = true;
    var (env, added, _, deletes, oldPath, oldItem, data) = FulfilEnv("ff15", onDeleted: _ =>
    {
        if (first) { first = false; throw new IOException("simulated delete failure"); }
    });
    Check("FF15a archived", env.Svc.StubItemCore(oldItem).ok);
    var rep = Replacement(data, "ExRecovery.mkv");
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("FF15a exception keeps the record", env.Reg.Snapshot().Count == 1 && env.Reg.Snapshot()[0].State == "stubbed",
        string.Join(",", env.Reg.Snapshot().Select(x => x.State + ":" + x.Title)));
    Check("FF15a one DeleteItem attempt", deletes.Count == 1, "deletes=" + deletes.Count);
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep }); // retry: stub file is gone now
    Check("FF15a retry retires the record (guard cleared via finally on exception)", env.Reg.Snapshot().Count == 0,
        string.Join(",", env.Reg.Snapshot().Select(x => x.State + ":" + x.Title)));
    Check("FF15a two DeleteItem attempts total", deletes.Count == 2, "deletes=" + deletes.Count);
    Check("FF15a stub gone", !File.Exists(oldPath));

    // (b) no permanent suppression: an ordinary fulfilment after the cycles above still
    // runs (a leaked guard would silently eat this one too - the record would stay).
    var (env2, added2, _, deletes2, _, oldItem2, data2) = FulfilEnv("ff15b");
    Check("FF15b archived", env2.Svc.StubItemCore(oldItem2).ok);
    var rep2 = Replacement(data2, "Afterwards.mkv");
    added2?.Invoke(null, new ItemChangeEventArgs { Item = rep2 });
    Check("FF15b fulfilment works after earlier cycles", env2.Reg.Snapshot().Count == 0 && deletes2.Count == 1,
        "records=" + env2.Reg.Snapshot().Count + " deletes=" + deletes2.Count);
});

Test("FF16 old-item lookup failure defers fulfilment - nothing removed, record kept; retry after repair fulfils", () =>
{
    // A failed lookup says NOTHING about the stale entry - it must never be read as
    // "absent" (which would skip the sibling guard and the entry-only delete) nor be
    // retried into deletion. Fulfilment defers; the record and the stub survive intact.
    bool failLookup = false;
    var (env, added, _, deletes, oldPath, oldItem, data) = FulfilEnv("ff16", onGetItemById: () =>
    {
        if (failLookup) throw new InvalidOperationException("simulated lookup failure");
    });
    Check("FF16 archived", env.Svc.StubItemCore(oldItem).ok);
    var stubLen = new FileInfo(oldPath).Length; // the stub replaced the real file
    failLookup = true;
    var rep = Replacement(data, "FailLookup.mkv");
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("FF16 lookup failure defers - record kept stubbed",
        env.Reg.Snapshot().Count == 1 && env.Reg.Snapshot()[0].State == "stubbed",
        string.Join(",", env.Reg.Snapshot().Select(x => x.State + ":" + x.Title)));
    Check("FF16 nothing removed on failure", deletes.Count == 0 && File.Exists(oldPath) && new FileInfo(oldPath).Length == stubLen,
        "deletes=" + deletes.Count);
    failLookup = false;
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("FF16 retry after repair fulfils", env.Reg.Snapshot().Count == 0 && deletes.Count == 1,
        "records=" + env.Reg.Snapshot().Count + " deletes=" + deletes.Count);
});

Test("FF21 real media planted at the recorded path DURING the old-item lookup is never deleted (check-to-delete race)", () =>
{
    // The lookup is the slow, re-entrant step: verification must happen AFTER it, and the
    // delete re-verifies ownership - a REAL file planted mid-lookup survives and nothing
    // is retired (reproduced against 5f7f069: the stub was verified pre-lookup, then the
    // planted 589,428-byte file was deleted on the stale evidence).
    bool plant = false;
    string opath = null;
    var (env, added, _, deletes, oldPath, oldItem, data) = FulfilEnv("ff21", onGetItemById: () =>
    {
        if (plant) BigFile(opath, 589428); // replace the verified stub with real media mid-lookup
    });
    opath = oldPath;
    Check("FF21 archived", env.Svc.StubItemCore(oldItem).ok);
    Check("FF21 stub file in place", File.Exists(oldPath) && StubFormat.Inspect(oldPath).IsConfirmedStub);
    var rep = Replacement(data, "Independent.mkv");
    plant = true; // arm the race window: the lookup that follows now sees the swap
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    plant = false;
    Check("FF21 planted real file survives", File.Exists(oldPath) && new FileInfo(oldPath).Length == 589428 && !StubFormat.Inspect(oldPath).IsConfirmedStub,
        "len=" + (File.Exists(oldPath) ? new FileInfo(oldPath).Length : -1));
    Check("FF21 no destructive cleanup", deletes.Count == 0, "deletes=" + deletes.Count);
    Check("FF21 record kept stubbed (not retired)", env.Reg.Snapshot().Count == 1 && env.Reg.Snapshot()[0].State == "stubbed",
        string.Join(",", env.Reg.Snapshot().Select(x => x.State + ":" + x.Title)));
    Check("FF21 replacement untouched", File.Exists(rep.Path) && new FileInfo(rep.Path).Length == 500000);
});

Test("FF22 two movies sharing ONLY a TMDB collection id never fulfil each other (blocker B1)", () =>
{
    var (env, added, _, deletes, oldPath, oldItem, data) = FulfilEnv("ff22");
    oldItem.ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "77", ["TmdbCollection"] = "555" };
    Check("FF22 archived", env.Svc.StubItemCore(oldItem).ok);
    File.Delete(oldPath); // Case A: the stub is gone; a differently-named replacement arrives
    var repB = Replacement(data, "Another Movie.mkv", tmdb: null);
    repB.ProviderIds = new Dictionary<string, string> { ["TmdbCollection"] = "555" }; // a DIFFERENT movie, same collection only
    added?.Invoke(null, new ItemChangeEventArgs { Item = repB });
    Check("FF22 record kept stubbed", env.Reg.Snapshot().Count == 1 && env.Reg.Snapshot()[0].State == "stubbed",
        string.Join(",", env.Reg.Snapshot().Select(x => x.State + ":" + x.Title)));
    Check("FF22 no cleanup", deletes.Count == 0, "deletes=" + deletes.Count);
    Check("FF22 replacement left alone", File.Exists(repB.Path) && new FileInfo(repB.Path).Length == 500000);
});

Test("FF23 a movie never fulfils an EPISODE's record on a colliding numeric provider id (blocker B2)", () =>
{
    var (env, added, _, deletes, oldPath, oldItem, data) = FulfilEnv("ff23");
    Check("FF23 archived", env.Svc.StubItemCore(oldItem).ok);
    // Re-type the record as an episode archive carrying the SAME numeric Tmdb id the
    // movie replacement has (a cross-type numeric collision).
    env.Reg.Mutate(oldItem.Id.ToString(), e => e.Kind = "episode");
    env.Reg.Save();
    var rep = Replacement(data, "Movie.mkv"); // Tmdb=77 - numerically collides with the episode record
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("FF23 original stub survives", File.Exists(oldPath) && StubFormat.Inspect(oldPath).IsConfirmedStub);
    Check("FF23 record kept stubbed", env.Reg.Snapshot().Count == 1 && env.Reg.Snapshot()[0].State == "stubbed",
        string.Join(",", env.Reg.Snapshot().Select(x => x.State)));
    Check("FF23 no cleanup", deletes.Count == 0, "deletes=" + deletes.Count);
});

Test("FF24 replacement vanishing DURING the lookup defers fulfilment - nothing removed, nothing retired (blocker B3)", () =>
{
    bool arm = false; string repPath = null;
    var (env, added, _, deletes, oldPath, oldItem, data) = FulfilEnv("ff24", onGetItemById: () =>
    {
        if (arm && repPath != null) File.Delete(repPath); // the restoration is undone mid-lookup
    });
    Check("FF24 archived", env.Svc.StubItemCore(oldItem).ok);
    File.Delete(oldPath);
    var rep = Replacement(data, "Vanish.mkv");
    repPath = rep.Path;
    arm = true;
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    arm = false;
    Check("FF24 record kept stubbed", env.Reg.Snapshot().Count == 1 && env.Reg.Snapshot()[0].State == "stubbed",
        string.Join(",", env.Reg.Snapshot().Select(x => x.State)));
    Check("FF24 no cleanup", deletes.Count == 0, "deletes=" + deletes.Count);
});

Test("FF25 replacement turning into another STUB during the lookup defers - the original archive survives (blocker B4)", () =>
{
    bool arm = false; string repPath = null;
    var (env, added, _, deletes, oldPath, oldItem, data) = FulfilEnv("ff25", onGetItemById: () =>
    {
        if (arm && repPath != null) File.WriteAllBytes(repPath, StubFormat.Build("opFF25x", "body"));
    });
    Check("FF25 archived", env.Svc.StubItemCore(oldItem).ok);
    Check("FF25 stub in place", File.Exists(oldPath) && StubFormat.Inspect(oldPath).IsConfirmedStub);
    var rep = Replacement(data, "Turned.mkv");
    repPath = rep.Path;
    arm = true;
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    arm = false;
    Check("FF25 original stub survives", File.Exists(oldPath) && StubFormat.Inspect(oldPath).IsConfirmedStub);
    Check("FF25 record kept stubbed", env.Reg.Snapshot().Count == 1 && env.Reg.Snapshot()[0].State == "stubbed",
        string.Join(",", env.Reg.Snapshot().Select(x => x.State)));
    Check("FF25 no cleanup", deletes.Count == 0, "deletes=" + deletes.Count);
});

Test("FF26 auto-fulfilment defers while the path is EXCLUDED, resumes once it lifts (S1)", () =>
{
    var (env, added, _, deletes, oldPath, oldItem, data) = FulfilEnv("ff26");
    Check("FF26 archived", env.Svc.StubItemCore(oldItem).ok);
    env.Svc.Cfg.ExcludedPaths = data; // the path becomes excluded AFTER the archive
    var rep = Replacement(data, "Excluded.mkv");
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("FF26 original stub survives while excluded", File.Exists(oldPath) && StubFormat.Inspect(oldPath).IsConfirmedStub);
    Check("FF26 record kept stubbed while excluded", env.Reg.Snapshot().Count == 1 && env.Reg.Snapshot()[0].State == "stubbed",
        string.Join(",", env.Reg.Snapshot().Select(x => x.State)));
    Check("FF26 no cleanup while excluded", deletes.Count == 0, "deletes=" + deletes.Count);
    env.Svc.Cfg.ExcludedPaths = ""; // exclusion lifted -> the same event fulfils
    added?.Invoke(null, new ItemChangeEventArgs { Item = rep });
    Check("FF26 fulfils once the exclusion lifts", env.Reg.Snapshot().Count == 0 && deletes.Count == 1,
        "records=" + env.Reg.Snapshot().Count + " deletes=" + deletes.Count);
});

// ================= v1.3.0 final round: container-indicator upgrade regressions =================
// The reported v1.2.1 bug: a fully archived show shows the ARCHIVED season poster but the
// SERIES carries no indicators. Shared fixture: series -> season -> one stubbed episode,
// query-aware episode list (AncestorIds honoured), ItemAdded capture. setup() mutates the
// episode list BEFORE the service constructor runs (self-heal sees it).
bool UnderANC(Guid a, BaseItem e, FakeSeason season, FakeSeries series)
{
    var p = e.ParentId;
    for (var i = 0; i < 4 && p != Guid.Empty; i++)
    {
        if (p == a) return true;
        p = p == season.Id ? season.ParentId : (p == series.Id ? Guid.Empty : Guid.Empty);
    }
    return false;
}

(Env Env, FakeSeries Series, FakeSeason Season, FakeEpisode Ep, EventHandler<ItemChangeEventArgs> Added, List<FakeEpisode> Eps, string Data)
ContainerEnv(string tag, Action<List<FakeEpisode>> setup = null, Action<PluginConfiguration> cfg = null, Action<FakeSeason> setupSeason = null)
{
    var data = Path.Combine(tmpRoot, tag + "-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var series = new FakeSeries { Id = Guid.NewGuid(), Name = "Show" + tag };
    var season = new FakeSeason { Id = Guid.NewGuid(), ParentId = series.Id, SeriesId = series.Id };
    var ep = new FakeEpisode { Id = Guid.NewGuid(), Name = "E1", ParentId = season.Id, SeriesId = series.Id, IndexNumber = 1, ParentIndexNumber = 1, Path = Path.Combine(data, "S01E01.mkv") };
    WriteStub(ep.Path, "op" + tag);
    var eps = new List<FakeEpisode> { ep };
    setup?.Invoke(eps);
    setupSeason?.Invoke(season);
    EventHandler<ItemChangeEventArgs> added = null;
    var reg = new StubRegistry(data);
    reg.Put(new StubEntry { ItemId = ep.Id.ToString(), Title = "E1", Path = ep.Path, State = "stubbed", OpId = "op" + tag, Kind = "episode", StubbedAt = DateTime.UtcNow.ToString("o") });
    reg.Save();
    var env = MakeEnv(data: data, reg: reg, cfg: cfg, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemAdded") { added = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList")
        {
            var q = a[0] as MediaBrowser.Controller.Entities.InternalItemsQuery;
            var anc = q?.AncestorIds;
            var hasAnc = anc != null && anc.Any();
            return eps.Cast<BaseItem>().Where(e => !hasAnc || anc.Any(x => UnderANC(x, e, season, series))).ToList();
        }
        if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == ep.Id ? (BaseItem)ep : g == season.Id ? season : g == series.Id ? series : null) : null;
        return null;
    });
    return (env, series, season, ep, added, eps, data);
}

Test("FF18 self-heal: episode with an EMPTY SeriesId still heals the series via the parent chain", () =>
{
    var (env, series, season, ep, _, _, _) = ContainerEnv("ff18", setup: eps => eps[0].SeriesId = Guid.Empty);
    Check("FF18 season marked", season.Name.EndsWith(" [Archived]"), season.Name);
    Check("FF18 series marked via parent-chain fallback", series.Name.EndsWith(" [Archived]"), series.Name);
});

Test("FF18b self-heal: the normal SeriesId path is unchanged", () =>
{
    var (env, series, season, ep, _, _, _) = ContainerEnv("ff18b");
    Check("FF18b season marked", season.Name.EndsWith(" [Archived]"), season.Name);
    Check("FF18b series marked", series.Name.EndsWith(" [Archived]"), series.Name);
});

Test("FF18c self-heal: episode AND season both lack a SeriesId - the season's parent still resolves the series", () =>
{
    var (env, series, season, ep, _, _, _) = ContainerEnv("ff18c",
        setup: eps => eps[0].SeriesId = Guid.Empty,
        setupSeason: s => s.SeriesId = Guid.Empty);
    Check("FF18c season marked", season.Name.EndsWith(" [Archived]"), season.Name);
    Check("FF18c series marked via the season's parent", series.Name.EndsWith(" [Archived]"), series.Name);
});

Test("FF19 add-walk: an empty season keeps a fully archived series marked; a real unarchived episode strips it", () =>
{
    var (env, series, season, ep, added, eps, data) = ContainerEnv("ff19");
    Check("FF19 series marked at startup", series.Name.EndsWith(" [Archived]"), series.Name);
    var season2 = new FakeSeason { Id = Guid.NewGuid(), ParentId = series.Id, SeriesId = series.Id };
    added?.Invoke(null, new ItemChangeEventArgs { Item = season2 });
    Check("FF19 empty season added -> series KEEPS its indicators", series.Name.EndsWith(" [Archived]"), series.Name);
    var ep2 = new FakeEpisode { Id = Guid.NewGuid(), Name = "E2", ParentId = season.Id, SeriesId = series.Id, IndexNumber = 2, ParentIndexNumber = 1, Path = Path.Combine(data, "S01E02.mkv") };
    BigFile(ep2.Path, 1000);
    eps.Add(ep2);
    added?.Invoke(null, new ItemChangeEventArgs { Item = ep2 });
    Check("FF19 real unarchived episode -> series indicators stripped", !series.Name.Contains("[Archived]"), series.Name);
    Check("FF19 season indicators stripped too", !season.Name.Contains("[Archived]"), season.Name);
});

Test("FF20 virtual (missing-episode) placeholders never block full-series classification; real unarchived episodes do", () =>
{
    // A virtual placeholder (Jellyfin's IsVirtualItem - pathless missing-episode stub) sits
    // under the series FROM THE START: the series must still heal as fully archived.
    var (env, series, season, ep, added, eps, data) = ContainerEnv("ff20", setup: list =>
    {
        var last = list[0];
        list.Add(new FakeEpisode { Id = Guid.NewGuid(), Name = "Missing", ParentId = last.ParentId, SeriesId = last.SeriesId, IndexNumber = 99, IsVirtualItem = true });
    });
    Check("FF20 virtual placeholder does not block - series marked", series.Name.EndsWith(" [Archived]"), series.Name);
    Check("FF20 season marked too", season.Name.EndsWith(" [Archived]"), season.Name);
    // A REAL unarchived episode must still strip.
    var ep2 = new FakeEpisode { Id = Guid.NewGuid(), Name = "E2", ParentId = season.Id, SeriesId = series.Id, IndexNumber = 2, ParentIndexNumber = 1, Path = Path.Combine(data, "S01E02.mkv") };
    BigFile(ep2.Path, 1000);
    eps.Add(ep2);
    added?.Invoke(null, new ItemChangeEventArgs { Item = ep2 });
    Check("FF20 real unarchived episode strips the series", !series.Name.Contains("[Archived]"), series.Name);
});

// ================= diagnostics ring buffer =================

Test("DG1 diagnostics: capacity, flood-merge, expiry, clear, concurrency, privacy shape", () =>
{
    DiagnosticsLog.Clear();
    DiagnosticsLog.SetClockForTests(() => new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc));
    try
    {
        // flood-merge: same code inside the window is ONE entry with a counter
        DiagnosticsLog.Record("t-a", "first");
        DiagnosticsLog.Record("t-a", "first");
        DiagnosticsLog.Record("t-a", "first");
        var snap = DiagnosticsLog.Snapshot();
        Check("DG1 same code merges with a counter", snap.Count == 1 && snap[0].Count == 3, "count=" + snap.Count + (snap.Count > 0 ? " n=" + snap[0].Count : ""));
        // capacity: 150 distinct codes -> at most 100 kept, oldest evicted
        for (var i = 0; i < 150; i++) DiagnosticsLog.Record("t-" + i, "m" + i);
        snap = DiagnosticsLog.Snapshot();
        Check("DG1 capacity bounded at 100", snap.Count == DiagnosticsLog.MaxEvents, "n=" + snap.Count);
        Check("DG1 oldest evicted", snap[0].Code == "t-50" && snap[^1].Code == "t-149", snap.Count > 0 ? snap[0].Code + ".." + snap[^1].Code : "-");
        // expiry: 24h+ later the buffer prunes
        DiagnosticsLog.SetClockForTests(() => new DateTime(2026, 12, 22, 11, 0, 0, DateTimeKind.Utc));
        DiagnosticsLog.Record("t-fresh", "new");
        snap = DiagnosticsLog.Snapshot();
        Check("DG1 24h expiry prunes", snap.Count == 1 && snap[0].Code == "t-fresh", "n=" + snap.Count);
        // clear
        DiagnosticsLog.Clear();
        Check("DG1 clear empties", DiagnosticsLog.Snapshot().Count == 0);
        // concurrency: no exceptions, bounded
        string ex = null;
        try { System.Threading.Tasks.Parallel.For(0, 4000, i => DiagnosticsLog.Record("t-c" + (i % 5), "m" + i)); }
        catch (Exception cex) { ex = cex.Message; }
        Check("DG1 concurrent recording is safe + bounded", ex == null && DiagnosticsLog.Snapshot().Count <= DiagnosticsLog.MaxEvents, ex);
        // privacy SHAPE: only the four predefined fields exist; representative messages carry
        // numbers only - no titles, paths or identifiers can enter through the API surface.
        var props = typeof(DiagnosticsLog.Entry).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance).Select(p => p.Name).OrderBy(x => x).ToArray();
        Check("DG1 entry shape is fixed (Time/Code/Message/Count)", string.Join(",", props) == "Code,Count,Message,Time", string.Join(",", props));
        DiagnosticsLog.Clear();
        DiagnosticsLog.Record("selfheal-summary", "Startup self-heal - 12 containers checked, 9 marked, 3 skipped");
        DiagnosticsLog.Record("radarr-unmonitor-failed", "Radarr unmonitor failed - HTTP 503 - archive itself succeeded");
        var msgs = string.Join("|", DiagnosticsLog.Snapshot().Select(e => e.Message));
        Check("DG1 messages carry only fixed text + numbers", !msgs.Contains('\\') && !msgs.Contains('/') && !msgs.Contains('"') && msgs.Contains("12 containers"), msgs);
    }
    finally { DiagnosticsLog.SetClockForTests(null); DiagnosticsLog.Clear(); }
});

Test("DG3 different failures under one code stay distinct inside the flood window (S3)", () =>
{
    DiagnosticsLog.Clear();
    DiagnosticsLog.SetClockForTests(() => new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc));
    try
    {
        DiagnosticsLog.Record("repair-partial", "Repair: container #1 - 1/2 episodes archived - not fully archived");
        DiagnosticsLog.Record("repair-partial", "Repair: container #2 - parent lookup failed - skipped");
        DiagnosticsLog.Record("repair-partial", "Repair: container #1 - 1/2 episodes archived - not fully archived");
        var snap = DiagnosticsLog.Snapshot();
        Check("DG3 distinct messages stay distinct", snap.Count == 2, "n=" + snap.Count + " | " + string.Join(" | ", snap.Select(e => e.Message)));
        Check("DG3 identical messages still merge", snap.Sum(e => e.Count) == 3 && snap.Any(e => e.Count == 2), string.Join("|", snap.Select(e => e.Code + ":" + e.Count)));
    }
    finally { DiagnosticsLog.SetClockForTests(null); DiagnosticsLog.Clear(); }
});

Test("DG2 diagnostics API is admin-only with the documented endpoints", () =>
{
    var auth = typeof(StubController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), false)
        .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().FirstOrDefault();
    Check("DG2 controller is Administrator-only", auth != null && (auth.Roles ?? "").Contains("Administrator"), auth?.Roles);
    var get = typeof(StubController).GetMethod("Diagnostics");
    var clr = typeof(StubController).GetMethod("DiagnosticsClear");
    Check("DG2 Diagnostics + Clear endpoints exist", get != null && clr != null);
    Check("DG2 GET route", get != null && get.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.HttpGetAttribute), false).Length == 1);
    Check("DG2 clear is POST", clr != null && clr.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.HttpPostAttribute), false).Length == 1);
});

Test("H19 diagnostics dashboard: bounded copy/clear UI, text rendering only (no HTML injection)", () =>
{
    string html = FindConfigPage();
    Check("H19 page found", html != null);
    html ??= "";
    Check("H19 copy + clear buttons", html.Contains("id=\"AodDiagCopy\"") && html.Contains("id=\"AodDiagClear\""));
    Check("H19 loads on open", html.Contains("aodLoadDiags();"));
    var diAt = html.IndexOf("function aodLoadDiags", StringComparison.Ordinal);
    var dcAt = html.IndexOf("function aodDiagCopy", StringComparison.Ordinal);
    Check("H19 events rendered as text, never HTML", diAt > 0 && dcAt > diAt && html.Contains("box.textContent = ''") && html.Contains("line.textContent =") && !html.Substring(diAt, dcAt - diAt).Contains("innerHTML"), "diAt=" + diAt + " dcAt=" + dcAt);
    Check("H19 clear posts to the API", html.Contains("ArchiveOnDelete/Diagnostics/Clear"));
    Check("H19 retention stated on the page", html.Contains("last 100 events") && html.Contains("cleared on restart"));
});

// ================= manual indicator repair (v1.3.0 addendum) =================

Test("RP1 repair restores a missing series indicator while the season stays correct", () =>
{
    var (env, series, season, ep, added, eps, data) = ContainerEnv("rp1");
    Check("RP1 pre: series+season marked", series.Name.EndsWith(" [Archived]") && season.Name.EndsWith(" [Archived]"), series.Name + " / " + season.Name);
    // stale state: the series lost its indicators (sidecar gone too), the season is still marked
    series.Name = "Showrp1";
    File.Delete(Path.Combine(data, "container-tag-" + series.Id));
    var r = env.Svc.RepairIndicators();
    Check("RP1 series re-marked", series.Name.EndsWith(" [Archived]"), series.Name);
    Check("RP1 season untouched", season.Name.EndsWith(" [Archived]"), season.Name);
    Check("RP1 honest counts", r.Checked >= 2 && r.Repaired >= 1 && r.Unresolved == 0,
        $"checked={r.Checked} repaired={r.Repaired} partial={r.Partial} unresolved={r.Unresolved}");
    CheckRepairMsg("RP1", r);
});

Test("RP2 repair reports a partially archived container honestly (census in diagnostics)", () =>
{
    DiagnosticsLog.Clear();
    var (env, series, season, ep, added, eps, data) = ContainerEnv("rp2", setup: list =>
    {
        var last = list[0];
        list.Add(new FakeEpisode { Id = Guid.NewGuid(), Name = "E2", ParentId = last.ParentId, SeriesId = last.SeriesId, IndexNumber = 2 });
    });
    Check("RP2 not marked while partial", !series.Name.Contains("[Archived]"), series.Name);
    var r = env.Svc.RepairIndicators();
    Check("RP2 partial counted", r.Partial >= 1 && r.Unresolved == 0, $"partial={r.Partial} unresolved={r.Unresolved}");
    CheckRepairMsg("RP2", r);
    var diag = string.Join("|", DiagnosticsLog.Snapshot().Select(e => e.Code + ":" + e.Message));
    Check("RP2 census in diagnostics (1/2)", diag.Contains("repair-partial") && diag.Contains("1/2 episodes archived"), diag);
});

Test("RP3 repeated repair is idempotent and never counts already-correct indicators as repaired", () =>
{
    var (env, series, season, ep, added, eps, data) = ContainerEnv("rp3");
    ep.Name = "E1"; // stale: the stubbed episode lost its indicators after construction
    var r1 = env.Svc.RepairIndicators();
    Check("RP3 stale episode repaired once", r1.Repaired == 1 && ep.Name.EndsWith(" [Archived]"), $"repaired={r1.Repaired} name={ep.Name}");
    var r2 = env.Svc.RepairIndicators(); // the second pass changes nothing
    Check("RP3 second pass repairs nothing", r2.Repaired == 0 && r2.Partial == 0, $"repaired={r2.Repaired} partial={r2.Partial}");
    CheckRepairMsg("RP3 pass1", r1);
    CheckRepairMsg("RP3 pass2", r2);
    Check("RP3 series stays marked", series.Name.EndsWith(" [Archived]"), series.Name);
});

Test("RP4 repair resolves a missing SeriesId through the parent chain", () =>
{
    var (env, series, season, ep, added, eps, data) = ContainerEnv("rp4", setup: list => list[0].SeriesId = Guid.Empty);
    var r = env.Svc.RepairIndicators();
    Check("RP4 series healed via parent chain", series.Name.EndsWith(" [Archived]"), series.Name);
    Check("RP4 no unresolved", r.Unresolved == 0, "unresolved=" + r.Unresolved);
    CheckRepairMsg("RP4", r);
});

Test("RP4b repair: episode AND season both lack a SeriesId - heal via the season's parent", () =>
{
    var (env, series, season, ep, added, eps, data) = ContainerEnv("rp4b",
        setup: list => list[0].SeriesId = Guid.Empty,
        setupSeason: s => s.SeriesId = Guid.Empty);
    var r = env.Svc.RepairIndicators();
    Check("RP4b series healed via the season's parent", series.Name.EndsWith(" [Archived]"), series.Name);
    Check("RP4b no unresolved", r.Unresolved == 0, "unresolved=" + r.Unresolved);
    CheckRepairMsg("RP4b", r);
});

Test("RP5 repair with an extra empty season: marked series keeps its indicators", () =>
{
    var (env, series, season, ep, added, eps, data) = ContainerEnv("rp5");
    var season2 = new FakeSeason { Id = Guid.NewGuid(), ParentId = series.Id, SeriesId = series.Id };
    added?.Invoke(null, new ItemChangeEventArgs { Item = season2 }); // add-walk: series still qualifies -> keeps
    var r = env.Svc.RepairIndicators();
    Check("RP5 series still marked after repair", series.Name.EndsWith(" [Archived]"), series.Name);
    Check("RP5 no false partial for the empty season (not registry-owned)", r.Unresolved == 0, "unresolved=" + r.Unresolved);
    CheckRepairMsg("RP5", r);
});

Test("RP6 repair respects the badge setting (markers applied, no badge work, no crash)", () =>
{
    var (env, series, season, ep, added, eps, data) = ContainerEnv("rp6", cfg: c => c.BadgeEnabled = false);
    var r = env.Svc.RepairIndicators();
    Check("RP6 markers still applied", series.Name.EndsWith(" [Archived]"), series.Name);
    Check("RP6 ran clean", r.Unresolved == 0, "unresolved=" + r.Unresolved);
    CheckRepairMsg("RP6", r);
});

Test("RP7 repair strips only plugin-claimed indicators - a user tag survives", () =>
{
    var (env, series, season, ep, added, eps, data) = ContainerEnv("rp7");
    series.Tags = (series.Tags ?? Array.Empty<string>()).Concat(new[] { "UserTag" }).ToArray();
    var ep2 = new FakeEpisode { Id = Guid.NewGuid(), Name = "E2", ParentId = season.Id, SeriesId = series.Id, IndexNumber = 2 };
    eps.Add(ep2); // now partially archived -> the strip path runs
    var r = env.Svc.RepairIndicators();
    Check("RP7 user tag preserved", series.Tags.Contains("UserTag"), string.Join(",", series.Tags ?? Array.Empty<string>()));
    Check("RP7 plugin tag removed with the strip", !(series.Tags ?? Array.Empty<string>()).Contains(StubService.ArchiveTag), string.Join(",", series.Tags ?? Array.Empty<string>()));
    Check("RP7 suffix removed", !series.Name.Contains("[Archived]"), series.Name);
});

Test("RP8 repair re-marks a stubbed movie leaf that lost its indicators", () =>
{
    var data = Path.Combine(tmpRoot, "rp8-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "M.mkv");
    WriteStub(pth, "opRP8"); // a real plugin stub at the recorded path - Reconcile keeps it stubbed
    var mv = MovieFile(pth, "M");
    var reg = new StubRegistry(data);
    PutEntry(reg, mv.Id.ToString(), pth, "stubbed", "opRP8");
    var env = MakeEnv(item: mv, data: data, reg: reg);
    mv.Name = "M"; // indicators lost AFTER construction (the startup Reconcile re-marks otherwise)
    var r = env.Svc.RepairIndicators();
    Check("RP8 movie re-marked", mv.Name.EndsWith(" [Archived]"), mv.Name);
    Check("RP8 counted as repaired", r.Repaired >= 1, "repaired=" + r.Repaired);
    CheckRepairMsg("RP8", r);
});

Test("RP9 repair never counts a pass whose metadata persist Jellyfin rejected (S2)", () =>
{
    var data = Path.Combine(tmpRoot, "rp9-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var pth = Path.Combine(data, "M.mkv");
    WriteStub(pth, "opRP9"); // a real plugin stub at the recorded path
    var mv = MovieFile(pth, "M");
    var reg = new StubRegistry(data);
    PutEntry(reg, mv.Id.ToString(), pth, "stubbed", "opRP9");
    var env = MakeEnv(item: mv, data: data, reg: reg, persistResult: false); // every persist is rejected
    mv.Name = "M"; // indicators lost AFTER construction (the startup Reconcile re-marks otherwise)
    var r = env.Svc.RepairIndicators();
    Check("RP9 rejected persist is NOT counted as repaired", r.Repaired == 0, "repaired=" + r.Repaired);
    CheckRepairMsg("RP9", r);
    Check("RP9 the attempt still ran in memory (deferred retry stands)", mv.Name.EndsWith(" [Archived]"), mv.Name);
});

Test("H20 repair dashboard wiring: button, API post, text rendering, admin endpoint", () =>
{
    string html = FindConfigPage();
    Check("H20 page found", html != null);
    html ??= "";
    Check("H20 button present", html.Contains("id=\"AodRepairBtn\""));
    Check("H20 posts to RepairIndicators", html.Contains("ArchiveOnDelete/RepairIndicators"));
    var s = html.IndexOf("Manual indicator repair", StringComparison.Ordinal);
    var e2 = html.IndexOf("aodPrefill();", s, StringComparison.Ordinal);
    Check("H20 result rendered as text, never HTML", s > 0 && e2 > s && !html.Substring(s, e2 - s).Contains("innerHTML"), "s=" + s + " e=" + e2);
    var mi = typeof(StubController).GetMethod("RepairIndicators");
    Check("H20 controller endpoint is POST", mi != null && mi.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.HttpPostAttribute), false).Length == 1);
});

// ---- RR: residue ignore rule (v1.3.2: purged-title directory remnants must not resurrect) ----
ResidueIgnoreRule NewRule(StubRegistry reg, string data) =>
    new ResidueIgnoreRule(reg, (ILibraryManager)MakeProxy(typeof(ILibraryManager),
        (m, a) => m.Name == "GetVirtualFolders" ? VFs(data) : null));
MediaBrowser.Model.IO.FileSystemMetadata DirMeta(string path) =>
    new() { FullName = path, IsDirectory = true, Exists = true };
List<MediaBrowser.Model.Entities.VirtualFolderInfo> VFsRoots(params string[] locs) => new()
{ new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = Guid.Empty.ToString(), Name = "default", Locations = locs } };

Test("RR1 candidates come only from deletion records (episode tombstone), never from unrelated dirs", () =>
{
    var data = Path.Combine(tmpRoot, "rr1-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var ep1 = Path.Combine(data, "tv", "Show", "Season 01", "Show S01E01.mkv");
    var ep2 = Path.Combine(data, "tv", "Show", "Season 01", "Show S01E02.mkv");
    var other = Path.Combine(data, "tv", "Other", "X.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(ep1)); Directory.CreateDirectory(Path.GetDirectoryName(other));
    BigFile(ep1, 100000); BigFile(ep2, 100000); BigFile(other, 100000);
    PutEntry(reg, Guid.NewGuid().ToString(), ep1, "deleted", "op1");   // purged episode tombstone
    PutEntry(reg, Guid.NewGuid().ToString(), ep2, "stubbed", "op2");   // archived (NOT purged): must not create candidates
    // a stubbed record in its OWN directory must not make that directory a candidate
    var onlyStubbed = Path.Combine(data, "tv", "OnlyStubbed", "X.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(onlyStubbed)); BigFile(onlyStubbed, 100000);
    PutEntry(reg, Guid.NewGuid().ToString(), onlyStubbed, "stubbed", "op3");
    var rule = NewRule(reg, data);
    rule.ShouldIgnore(DirMeta(Path.Combine(data, "tv")), null); // force index build
    var c = rule.CandidatesForTest;
    Check("RR1 tombstone dir + ancestors are candidates",
        c.Contains(Path.Combine(data, "tv", "Show", "Season 01")) && c.Contains(Path.Combine(data, "tv", "Show")));
    Check("RR1 unrelated dir is not a candidate", !c.Contains(Path.Combine(data, "tv", "Other")));
    Check("RR1 stubbed-only directory creates no candidate of its own",
        !c.Contains(Path.Combine(data, "tv", "OnlyStubbed")));
});

Test("RR2 an old episode tombstone never hides an active dir: media present => visible", () =>
{
    var data = Path.Combine(tmpRoot, "rr2-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var ep = Path.Combine(data, "tv", "Show", "Season 01", "Show S01E01.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(ep)); BigFile(ep, 100000);
    PutEntry(reg, Guid.NewGuid().ToString(), ep, "deleted", "op1");
    File.Delete(ep); // purge semantics: the stub file is gone, the directory remains
    var rule = NewRule(reg, data);
    // Season 02 holds real media: the Show ancestor must stay visible despite the tombstone
    var s2 = Path.Combine(data, "tv", "Show", "Season 02");
    Directory.CreateDirectory(s2); BigFile(Path.Combine(s2, "Show S02E01.mkv"), 100000);
    Check("RR2 show dir with active season stays visible",
        !rule.ShouldIgnore(DirMeta(Path.Combine(data, "tv", "Show")), null));
    // Season 01 itself: sidecar-only remnant => hidden
    File.WriteAllText(Path.Combine(data, "tv", "Show", "Season 01", "Show S01E01.nfo"), "<x/>");
    Check("RR2 sidecar-only purged dir is suppressed",
        rule.ShouldIgnore(DirMeta(Path.Combine(data, "tv", "Show", "Season 01")), null));
    // archived-but-not-purged stub file (video extension) present => visible
    var mixed = Path.Combine(data, "tv", "Show", "Season 03");
    Directory.CreateDirectory(mixed);
    File.WriteAllBytes(Path.Combine(mixed, "Show S03E01.mkv"), StubFormat.Build("opX", "body"));
    Check("RR2 dir with a live archive stub stays visible", !rule.ShouldIgnore(DirMeta(mixed), null));
});

Test("RR3 fail-open: unknown files, deep trees, reparse points and missing dirs are never hidden", () =>
{
    var data = Path.Combine(tmpRoot, "rr3-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var ep = Path.Combine(data, "tv", "Show", "Season 01", "E01.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(ep)); BigFile(ep, 100000);
    PutEntry(reg, Guid.NewGuid().ToString(), ep, "deleted", "op1");
    File.Delete(ep); // purge semantics: only the directory remains
    var rule = NewRule(reg, data);
    var s1 = Path.Combine(data, "tv", "Show", "Season 01");
    // unknown file type => visible
    File.WriteAllText(Path.Combine(s1, "keep.me"), "x");
    Check("RR3 unknown file keeps dir visible", !rule.ShouldIgnore(DirMeta(s1), null));
    File.Delete(Path.Combine(s1, "keep.me"));
    // deep chain (> MaxDepth) => visible (conservative, not judged a remnant)
    var chain = new List<string>();
    var deep = s1;
    for (int i = 0; i < 20; i++) { deep = Path.Combine(deep, "d" + i); chain.Add(deep); Directory.CreateDirectory(deep); }
    Check("RR3 depth overflow stays visible", !rule.ShouldIgnore(DirMeta(s1), null));
    for (int i = chain.Count - 1; i >= 0; i--) Directory.Delete(chain[i]); // isolate the junction check below
    // reparse point => visible, target never judged
    if (OperatingSystem.IsWindows())
    {
        var target = Path.Combine(data, "outside"); Directory.CreateDirectory(target);
        var link = Path.Combine(s1, "link");
        var psi = new System.Diagnostics.ProcessStartInfo("cmd", "/c mklink /J " + "\"" + link + "\" " + "\"" + target + "\"")
            { RedirectStandardOutput = true, UseShellExecute = false };
        using var p = System.Diagnostics.Process.Start(psi); p.WaitForExit();
        Check("RR3 junction present for fail-open test", Directory.Exists(link));
        Check("RR3 reparse point keeps dir visible", !rule.ShouldIgnore(DirMeta(s1), null));
        // a CANDIDATE that is itself a junction: judged through the link = wrong;
        // the candidate's own reparse state must fail open even when the target
        // looks like a remnant.
        var linkTarget = Path.Combine(data, "linktarget");
        Directory.CreateDirectory(Path.Combine(linkTarget, "sub"));
        File.WriteAllText(Path.Combine(linkTarget, "sub", "x.nfo"), "x");
        var linkShow = Path.Combine(data, "tv", "LinkShow");
        var psi2 = new System.Diagnostics.ProcessStartInfo("cmd", "/c mklink /J " + "\"" + linkShow + "\" " + "\"" + linkTarget + "\"")
            { RedirectStandardOutput = true, UseShellExecute = false };
        using var p2 = System.Diagnostics.Process.Start(psi2); p2.WaitForExit();
        var linkShowEntry = Path.Combine(data, "tv", "LinkShow", "Gone.mkv"); // tombstoned file "inside" the link
        PutEntry(reg, Guid.NewGuid().ToString(), linkShowEntry, "deleted", "opL");
        rule.ShouldIgnore(DirMeta(data), null); // rebuild index with the new tombstone
        Check("RR3 candidate that is itself a junction stays visible", !rule.ShouldIgnore(DirMeta(linkShow), null));
    }
    // missing dir => visible (Exists=false)
    Check("RR3 vanished dir is not hidden", !rule.ShouldIgnore(new MediaBrowser.Model.IO.FileSystemMetadata { FullName = Path.Combine(s1, "gone"), IsDirectory = true, Exists = false }, null));
});

Test("RR4 reacquisition: media returning to a hidden dir makes it visible without a registry change", () =>
{
    var data = Path.Combine(tmpRoot, "rr4-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var ep = Path.Combine(data, "tv", "Show", "Season 01", "E01.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(ep)); BigFile(ep, 100000);
    PutEntry(reg, Guid.NewGuid().ToString(), ep, "deleted", "op1");
    File.Delete(ep); // purge semantics
    var rule = NewRule(reg, data);
    var s1 = Path.Combine(data, "tv", "Show", "Season 01");
    File.WriteAllText(Path.Combine(s1, "E01.nfo"), "<x/>");
    Check("RR4 sidecar-only dir hidden", rule.ShouldIgnore(DirMeta(s1), null));
    BigFile(Path.Combine(s1, "Show S01E01.mkv"), 200000); // manual restore / Sonarr / Radarr drop
    Check("RR4 dir with returned media visible again", !rule.ShouldIgnore(DirMeta(s1), null));
});

Test("RR5 index rebuilds only on registry change (no per-call registry scan)", () =>
{
    var data = Path.Combine(tmpRoot, "rr5-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var ep = Path.Combine(data, "tv", "Show", "Season 01", "E01.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(ep)); BigFile(ep, 100000);
    PutEntry(reg, Guid.NewGuid().ToString(), ep, "deleted", "op1");
    var rule = NewRule(reg, data);
    rule.ShouldIgnore(DirMeta(Path.Combine(data, "tv", "Show")), null);
    var c1 = rule.CandidatesForTest;
    for (int i = 0; i < 5; i++) rule.ShouldIgnore(DirMeta(Path.Combine(data, "tv", "Show")), null);
    Check("RR5 index not rebuilt while registry is unchanged", ReferenceEquals(c1, rule.CandidatesForTest));
    reg.Save(); // persistence alone must not invalidate
    rule.ShouldIgnore(DirMeta(Path.Combine(data, "tv", "Show")), null);
    Check("RR5 save without change does not rebuild", ReferenceEquals(c1, rule.CandidatesForTest));
    var ep2 = Path.Combine(data, "tv", "Show2", "E01.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(ep2)); BigFile(ep2, 100000);
    var id2 = Guid.NewGuid().ToString();
    PutEntry(reg, id2, ep2, "deleted", "op2"); // bump
    rule.ShouldIgnore(DirMeta(Path.Combine(data, "tv", "Show2")), null);
    Check("RR5 registry change rebuilds and picks up the new record",
        !ReferenceEquals(c1, rule.CandidatesForTest) && rule.CandidatesForTest.Contains(Path.Combine(data, "tv", "Show2")));
    // Remove invalidates (record retires -> candidate disappears)
    var c2 = rule.CandidatesForTest;
    reg.Remove(id2);
    rule.ShouldIgnore(DirMeta(Path.Combine(data, "tv", "Show2")), null);
    Check("RR5 Remove invalidates and drops the candidate",
        !ReferenceEquals(c2, rule.CandidatesForTest) && !rule.CandidatesForTest.Contains(Path.Combine(data, "tv", "Show2")));
    // Mutate invalidates
    var id3 = Guid.NewGuid().ToString();
    PutEntry(reg, id3, ep2, "deleted", "op3");
    var c3 = rule.CandidatesForTest;
    reg.Mutate(id3, x => x.Title = "Mutated");
    rule.ShouldIgnore(DirMeta(Path.Combine(data, "tv", "Show2")), null);
    Check("RR5 Mutate invalidates", !ReferenceEquals(c3, rule.CandidatesForTest));
});

Test("RR6 library root is never a candidate; root-level tombstone contributes nothing", () =>
{
    var data = Path.Combine(tmpRoot, "rr6-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var rootFile = Path.Combine(data, "M.mkv"); BigFile(rootFile, 100000);
    var subFile = Path.Combine(data, "sub", "M.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(subFile)); BigFile(subFile, 100000);
    PutEntry(reg, Guid.NewGuid().ToString(), rootFile, "deleted", "op1");
    PutEntry(reg, Guid.NewGuid().ToString(), subFile, "deleted", "op2");
    var rule = NewRule(reg, data);
    rule.ShouldIgnore(DirMeta(data), null);
    var c = rule.CandidatesForTest;
    Check("RR6 library root never hidden", !rule.ShouldIgnore(DirMeta(data), null) && !c.Contains(data));
    Check("RR6 child of root is a candidate (sub)", c.Contains(Path.Combine(data, "sub")));
});

Test("RR7 nested empty/sidecar-only subtree is a remnant; anything else is not", () =>
{
    var data = Path.Combine(tmpRoot, "rr7-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var ep = Path.Combine(data, "tv", "Show", "E01.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(ep)); BigFile(ep, 100000);
    PutEntry(reg, Guid.NewGuid().ToString(), ep, "deleted", "op1");
    File.Delete(ep); // purge semantics
    var rule = NewRule(reg, data);
    var show = Path.Combine(data, "tv", "Show");
    Directory.CreateDirectory(Path.Combine(show, "Bonus", "Extras"));
    File.WriteAllText(Path.Combine(show, "Show.nfo"), "<x/>");
    File.WriteAllText(Path.Combine(show, "Bonus", "poster.jpg"), "x");
    Check("RR7 empty + sidecar-only nesting is suppressed", rule.ShouldIgnore(DirMeta(show), null));
    BigFile(Path.Combine(show, "Bonus", "Extras", "scene.mkv"), 100000);
    Check("RR7 one real file anywhere in the tree keeps it visible", !rule.ShouldIgnore(DirMeta(show), null));
});

Test("RR8 re-requested tombstones keep shell-only dirs hidden until media returns (no reacquisition interference)", () =>
{
    var data = Path.Combine(tmpRoot, "rr8-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    // purged title whose re-request was accepted: same remnant shape, state re-requested
    var ep = Path.Combine(data, "tv", "ReReq", "Season 01", "E01.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(ep));
    PutEntry(reg, Guid.NewGuid().ToString(), ep, "re-requested", "opR");
    var rule = NewRule(reg, data);
    var s1 = Path.Combine(data, "tv", "ReReq", "Season 01");
    File.WriteAllText(Path.Combine(s1, "E01.nfo"), "<x/>");
    Check("RR8 re-requested sidecar-only dir is hidden", rule.ShouldIgnore(DirMeta(s1), null));
    Check("RR8 ancestors are candidates", rule.CandidatesForTest.Contains(Path.Combine(data, "tv", "ReReq")));
    BigFile(Path.Combine(s1, "Show S01E01.mkv"), 100000); // provider media lands
    Check("RR8 returned media makes it visible (reacquisition intact)", !rule.ShouldIgnore(DirMeta(s1), null));
    // states that are NOT purge remnants must not create candidates
    var ep2 = Path.Combine(data, "tv", "Back", "Season 01", "E01.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(ep2));
    PutEntry(reg, Guid.NewGuid().ToString(), ep2, "restored", "opS");
    var ep3 = Path.Combine(data, "tv", "Miss", "Season 01", "E01.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(ep3));
    PutEntry(reg, Guid.NewGuid().ToString(), ep3, "missing", "opM");
    rule.ShouldIgnore(DirMeta(data), null); // rebuild index
    Check("RR8 restored/missing states create no candidates",
        !rule.CandidatesForTest.Contains(Path.Combine(data, "tv", "Back")) && !rule.CandidatesForTest.Contains(Path.Combine(data, "tv", "Miss")));
});

Test("RR9 library-root lookup failure stays fail-open; recovery rebuilds without a registry mutation", () =>
{
    var data = Path.Combine(tmpRoot, "rr9-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var ep = Path.Combine(data, "tv", "Show", "Season 01", "Show S01E01.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(ep)); BigFile(ep, 100000);
    PutEntry(reg, Guid.NewGuid().ToString(), ep, "deleted", "op1");
    File.Delete(ep); // purge semantics: the directory remnant remains
    var s1 = Path.Combine(data, "tv", "Show", "Season 01");
    File.WriteAllText(Path.Combine(s1, "Show S01E01.nfo"), "<x/>");
    var v0 = reg.Version;
    bool libDown = true;
    long clock = 0;
    var rule = new ResidueIgnoreRule(reg, (ILibraryManager)MakeProxy(typeof(ILibraryManager), (m, a) =>
    {
        if (m.Name != "GetVirtualFolders") return null;
        if (libDown) throw new IOException("virtual folders unavailable");
        return VFsRoots(Path.Combine(data, "tv"));
    })) { ClockMs = () => clock };
    Check("RR9 lookup failure leaves the remnant VISIBLE (no unbounded index)", !rule.ShouldIgnore(DirMeta(s1), null));
    libDown = false;
    clock += ResidueIgnoreRule.RootRecheckIntervalMs; // the failed lookup backed the retry off to the next window
    Check("RR9 recovery re-hides it - retry without any registry mutation", rule.ShouldIgnore(DirMeta(s1), null));
    Check("RR9 registry version untouched", reg.Version == v0, "before=" + v0 + " after=" + reg.Version);
    Check("RR9 candidates stop at the confirmed root", rule.CandidatesForTest.Contains(s1) && !rule.CandidatesForTest.Contains(data), "candidates=" + string.Join(" | ", rule.CandidatesForTest));
});

Test("RR10 a library-root change rebuilds the index (no registry mutation)", () =>
{
    var data = Path.Combine(tmpRoot, "rr10-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var ep = Path.Combine(data, "tv", "Show", "Season 01", "Show S01E01.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(ep)); BigFile(ep, 100000);
    PutEntry(reg, Guid.NewGuid().ToString(), ep, "deleted", "op1");
    var roots = new[] { Path.Combine(data, "tv") };
    long clock = 0;
    var rule = new ResidueIgnoreRule(reg, (ILibraryManager)MakeProxy(typeof(ILibraryManager),
        (m, a) => m.Name == "GetVirtualFolders" ? VFsRoots(roots) : null)) { ClockMs = () => clock };
    rule.ShouldIgnore(DirMeta(Path.Combine(data, "tv", "Show")), null);
    Check("RR10 walk stops below the root", rule.CandidatesForTest.Contains(Path.Combine(data, "tv", "Show")) && !rule.CandidatesForTest.Contains(Path.Combine(data, "tv")));
    roots = new[] { data }; // root moves UP: the tv-level dir joins the candidate set
    clock += ResidueIgnoreRule.RootRecheckIntervalMs; // root drift is re-enumerated at most once per window, never per call
    rule.ShouldIgnore(DirMeta(Path.Combine(data, "tv", "Show")), null);
    Check("RR10 root change rebuilds without a registry mutation", rule.CandidatesForTest.Contains(Path.Combine(data, "tv")), "candidates=" + string.Join(" | ", rule.CandidatesForTest));
});

Test("RR11 a record outside every confirmed library root derives no candidates", () =>
{
    var data = Path.Combine(tmpRoot, "rr11-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var outDir = Path.Combine(tmpRoot, "rr11-out-" + Guid.NewGuid().ToString("N"));
    var ep = Path.Combine(outDir, "Show", "Season 01", "X S01E01.mkv");
    Directory.CreateDirectory(Path.GetDirectoryName(ep)); BigFile(ep, 100000);
    PutEntry(reg, Guid.NewGuid().ToString(), ep, "deleted", "op1");
    File.Delete(ep);
    var show = Path.Combine(outDir, "Show");
    File.WriteAllText(Path.Combine(show, "X S01E01.nfo"), "<x/>");
    var rule = new ResidueIgnoreRule(reg, (ILibraryManager)MakeProxy(typeof(ILibraryManager),
        (m, a) => m.Name == "GetVirtualFolders" ? VFsRoots(Path.Combine(data, "tv")) : null));
    Check("RR11 out-of-boundary remnant stays visible", !rule.ShouldIgnore(DirMeta(show), null));
    Check("RR11 no candidates derived outside the boundary", rule.CandidatesForTest.Count == 0, "candidates=" + string.Join(" | ", rule.CandidatesForTest));
    Directory.Delete(outDir, true);
});

// ============ DL: cross-thread ItemUpdated continuations must never deadlock the marker gate ============
// The PrMeta hang (evidence 2026-12-24): Jellyfin's UpdateItemsAsync is async - the
// ItemUpdated raise can run on a THREAD-POOL continuation. A command thread holding a
// per-item marker gate while it blocks in UpdateToRepositoryAsync(...).GetResult() then
// waits for that very continuation, and the handler blocks on the gate the wating thread
// holds: circular wait, permanent hang (the purge blocks forever behind the path lock).
// Event-driven marker paths must never block on the gate - they defer via the pending
// flags, and the deferred work converges through the existing retry mechanisms.

Test("DL1 cross-thread continuation: the archive post-swap never deadlocks; the deferred apply converges", () =>
{
    var data = Path.Combine(tmpRoot, "dl1-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth, "DL1");
    var reg = new StubRegistry(data);
    EventHandler<ItemChangeEventArgs> captured = null;
    var env = MakeEnv(item: item, data: data, reg: reg, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { captured = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return new List<BaseItem> { item };
        if (m.Name == "GetItemById") return a[0] is Guid g && g == item.Id ? item : null;
        return null;
    }, svcFactory: (l, u2, us, rg, se, lg) => new CrossThreadFiringStubService(l, u2, us, rg, se, lg));
    var svc = (CrossThreadFiringStubService)env.Svc;
    svc.Captured = captured; // EVERY persist raises ItemUpdated on a pool thread (the continuation hop)
    Check("DL1 archive ok despite the cross-thread continuation", svc.StubItemCore(item).ok);
    Check("DL1 no circular wait (the handler completed while the gate was held)", !svc.DeadlockDetected);
    Check("DL1 marker applied exactly once", item.Name == "DL1 [Archived]" && item.Tags.Count(t => t == StubService.ArchiveTag) == 1, item.Name);
    // the busy-gate deferral recorded ApplyPending: the NEXT event must consume it
    Check("DL1 deferral recorded ApplyPending", reg.FindByItem(item.Id.ToString()).ApplyPending);
    captured?.Invoke(null, new ItemChangeEventArgs { Item = item });
    Check("DL1 deferred pass converged (flag consumed, marker intact)",
        !reg.FindByItem(item.Id.ToString()).ApplyPending && item.Name == "DL1 [Archived]");
    Check("DL1 still no deadlock after convergence", !svc.DeadlockDetected);
});

Test("DL2 cross-thread continuation: a strip persist the repository DEFERS converges via MarkersPending (the nested event hits the in-flight guard first)", () =>
{
    var data = Path.Combine(tmpRoot, "dl2-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth, "DL2");
    var reg = new StubRegistry(data);
    EventHandler<ItemChangeEventArgs> captured = null;
    var env = MakeEnv(item: item, data: data, reg: reg, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { captured = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return new List<BaseItem> { item };
        if (m.Name == "GetItemById") return a[0] is Guid g && g == item.Id ? item : null;
        return null;
    }, svcFactory: (l, u2, us, rg, se, lg) => new CrossThreadFiringStubService(l, u2, us, rg, se, lg));
    var svc = (CrossThreadFiringStubService)env.Svc;
    svc.Captured = captured;
    Check("DL2 archived", svc.StubItemCore(item).ok);
    svc.CrossThreadFires = 0; svc.DeadlockDetected = false;
    // restore: placeholder out, real file back - the strip's persist FAILS (the deferred
    // path). The cross-thread handler's nested strip returns at the _stripInFlight guard
    // (the command strip owns the item), so convergence is proven through the flag, not
    // the gate - DL3 covers the true gate-busy strip defer.
    env.Svc.UnstubItem(item.Id.ToString(), false);
    File.WriteAllBytes(pth, new byte[400000]);
    env.Reg.Mutate(item.Id.ToString(), x => x.MarkersPending = true);
    svc.Result = false;
    var (okR, msgR) = env.Svc.UnstubItem(item.Id.ToString(), false);
    Check("DL2 restore ran (strip persist deferred)", okR && !svc.DeadlockDetected, msgR);
    Check("DL2 in-memory strip happened, flag kept (persist failed)", !item.Name.EndsWith(" [Archived]") && reg.FindByItem(item.Id.ToString()).MarkersPending, item.Name);
    // convergence: the next event re-runs the strip through the now-free gate
    svc.Result = true;
    captured?.Invoke(null, new ItemChangeEventArgs { Item = item });
    Check("DL2 deferred strip converged (MarkersPending cleared)", !reg.FindByItem(item.Id.ToString()).MarkersPending);
    Check("DL2 still no deadlock", !svc.DeadlockDetected && svc.CrossThreadFires > 0, "fires=" + svc.CrossThreadFires);
});

Test("DL3 a gate-busy event-driven strip (restore detection under a command apply) defers via MarkersPending and converges", () =>
{
    var data = Path.Combine(tmpRoot, "dl3-" + Guid.NewGuid().ToString("N"));
    var pth = BigFile(Path.Combine(data, "T.mkv"), 400000);
    var item = MovieFile(pth, "DL3");
    var reg = new StubRegistry(data);
    EventHandler<ItemChangeEventArgs> captured = null;
    var env = MakeEnv(item: item, data: data, reg: reg, libOverride: (m, a) =>
    {
        if (m.Name == "add_ItemUpdated") { captured = (EventHandler<ItemChangeEventArgs>)a[0]; return null; }
        if (m.Name == "GetVirtualFolders") return VFs(data);
        if (m.Name == "GetItemList") return new List<BaseItem> { item };
        if (m.Name == "GetItemById") return a[0] is Guid g && g == item.Id ? item : null;
        return null;
    }, svcFactory: (l, u2, us, rg, se, lg) => new BlockingPersistStubService(l, u2, us, rg, se, lg));
    var svc = (BlockingPersistStubService)env.Svc;
    Check("DL3 archived", svc.StubItemCore(item).ok);
    // A refresh overwrote the markers in memory: the command apply below has work to do
    // (changed=true -> persist -> blocked under the gate).
    item.Name = "DL3"; item.Overview = "provider text"; item.Tags = new[] { "Provider Tag" };
    // A command-side apply holds the gate with its persist blocked; meanwhile a restore
    // event (real file back) runs TryDetectRestore -> StripMarkers(eventDriven): the gate
    // is busy and _stripInFlight is free, so the TRUE gate-busy defer branch must fire
    // (MarkersPending false -> true) and the handler must return without blocking.
    File.WriteAllBytes(pth, new byte[400000]); // real file at the recorded path
    svc.Block = true;
    var release = new System.Threading.ManualResetEventSlim(false);
    svc.Release = release;
    var inPersist = new System.Threading.ManualResetEventSlim(false);
    svc.InPersist = inPersist;
    var x = System.Threading.Tasks.Task.Run(() => InvokePriv(env.Svc, "ApplyMarkers", item, false));
    Check("DL3 command apply reached the blocked persist", inPersist.Wait(5000));
    var done = new System.Threading.ManualResetEventSlim(false);
    System.Threading.ThreadPool.QueueUserWorkItem(_ =>
    {
        try { captured?.Invoke(null, new ItemChangeEventArgs { Item = item }); }
        finally { done.Set(); }
    });
    Check("DL3 handler completed while the command held the gate (no block)", done.Wait(5000));
    var ent = reg.FindByItem(item.Id.ToString());
    Check("DL3 restore detected + strip deferred via MarkersPending", ent != null && ent.State == "restored" && ent.MarkersPending, (ent?.State ?? "null") + " pending=" + ent?.MarkersPending);
    release.Set();
    svc.Block = false;
    try { x.Wait(5000); } catch (Exception ex) { Console.WriteLine("DL3 X exception: " + ex.ToString()); }
    // convergence: the next event runs the deferred strip through the now-free gate
    captured?.Invoke(null, new ItemChangeEventArgs { Item = item });
    var ent2 = reg.FindByItem(item.Id.ToString());
    Check("DL3 deferred strip converged (MarkersPending cleared)", ent2 != null && !ent2.MarkersPending);
});

// ================= bug-fix pins (final bug-review handoff: Section A + verified B items) =================

Test("A2 registry entries never alias across the boundary (Put/reads deep-copy) + evidence counter exact", () =>
{
    var data = Path.Combine(tmpRoot, "a2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var id1 = Guid.NewGuid();
    var e1 = new StubEntry { ItemId = id1.ToString(), Title = "T1", Path = Path.Combine(data, "a.mkv"), State = "stubbed", IdentityLibraryRoot = "r1", IdentityProviderIds = new Dictionary<string, string> { ["Tmdb"] = "1" } };
    reg.Put(e1);
    var id2 = Guid.NewGuid();
    reg.Put(new StubEntry { ItemId = id2.ToString(), Title = "T2", Path = Path.Combine(data, "b.mkv"), State = "stubbed" }); // no evidence
    Check("A2 counter: one evidence record counted", reg.AnyIdentityEvidence);
    // mutate the ORIGINAL after Put: the live entry must not change (f0408e4 counter machinery intact)
    e1.Title = "mutated";
    e1.IdentityProviderIds["Tmdb"] = "999";
    e1.IdentityLibraryRoot = null;
    var snap = reg.Snapshot();
    var s1 = snap.First(x => x.ItemId == id1.ToString());
    Check("A2 Put deep-copies (original mutations stay out)", s1.Title == "T1" && s1.IdentityProviderIds["Tmdb"] == "1" && s1.IdentityLibraryRoot == "r1", s1.Title + "|" + s1.IdentityLibraryRoot);
    // mutate a RETURNED copy: the live entry must not change either
    s1.IdentityProviderIds["Tmdb"] = "777";
    var live = reg.FindByItem(id1.ToString());
    Check("A2 reads deep-copy (copy mutations stay out)", live.IdentityProviderIds["Tmdb"] == "1", live.IdentityProviderIds["Tmdb"]);
    // counter equivalence: retiring the evidence record drops the fast-path gate
    reg.Remove(id1.ToString());
    Check("A2 counter equivalence after remove", !reg.AnyIdentityEvidence);
});

Test("A3 sanitize: null elements are corruption; duplicate claims collapse last-wins (registry + journal)", () =>
{
    var data = Path.Combine(tmpRoot, "a3-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    // registry: a null element quarantines exactly like malformed JSON
    File.WriteAllText(Path.Combine(data, "registry.json"), "[{\"ItemId\":\"a\"},null,{\"ItemId\":\"b\"}]");
    var reg = new StubRegistry(data);
    Check("A3 registry null element quarantined", reg.CorruptionDetected && Directory.GetFiles(data, "registry.json.corrupt-*").Length == 1 && File.Exists(Path.Combine(data, "registry.corruption.lock")));
    // registry: duplicate item ids collapse to the LAST record
    var data2 = Path.Combine(tmpRoot, "a3b-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data2);
    var gid = Guid.NewGuid();
    var p1 = data2.Replace("\\", "/") + "/x.mkv";
    var p2 = data2.Replace("\\", "/") + "/y.mkv";
    File.WriteAllText(Path.Combine(data2, "registry.json"),
        "[{\"ItemId\":\"" + gid + "\",\"Title\":\"first\",\"Path\":\"" + p1 + "\",\"State\":\"stubbed\"}," +
        "{\"ItemId\":\"" + gid + "\",\"Title\":\"last\",\"Path\":\"" + p2 + "\",\"State\":\"stubbed\"}]");
    var reg2 = new StubRegistry(data2);
    var kept = reg2.FindByItem(gid.ToString());
    Check("A3 duplicate item id collapses last-wins", !reg2.CorruptionDetected && kept != null && kept.Title == "last" && reg2.Count == 1, "count=" + reg2.Count + " title=" + kept?.Title);
    // journal: null element quarantines; duplicate OpIds collapse last-wins
    var jdir = Path.Combine(tmpRoot, "a3j-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(jdir);
    File.WriteAllText(Path.Combine(jdir, "journal.json"), "[{\"OpId\":\"op1\",\"Path\":\"p\"},null]");
    var l1 = StubJournal.Load(jdir, out var c1);
    Check("A3 journal null element quarantined", c1 && l1.Count == 0 && StubJournal.IsLockedOut(jdir));
    var jdir2 = Path.Combine(tmpRoot, "a3j2-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(jdir2);
    File.WriteAllText(Path.Combine(jdir2, "journal.json"), "[{\"OpId\":\"op1\",\"Path\":\"old\"},{\"OpId\":\"op1\",\"Path\":\"new\"}]");
    var l2 = StubJournal.Load(jdir2, out var c2);
    Check("A3 journal duplicate OpId last-wins", !c2 && l2.Count == 1 && l2[0].Path == "new", "count=" + l2.Count);
});

Test("Top-level null registry/journal documents are corruption, never an invented empty record", () =>
{
    var data = Path.Combine(tmpRoot, "nulldoc-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    File.WriteAllText(Path.Combine(data, "registry.json"), "null");
    var reg = new StubRegistry(data);
    Check("registry top-level null quarantined + locked out", reg.CorruptionDetected && reg.Count == 0
        && Directory.GetFiles(data, "registry.json.corrupt-*").Length == 1
        && File.Exists(Path.Combine(data, "registry.corruption.lock")));
    var jdir = Path.Combine(tmpRoot, "nulldocj-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(jdir);
    File.WriteAllText(Path.Combine(jdir, "journal.json"), "null");
    var l = StubJournal.Load(jdir, out var corrupted);
    Check("journal top-level null quarantined + lockout", corrupted && l.Count == 0 && StubJournal.IsLockedOut(jdir)
        && Directory.GetFiles(jdir, "journal.json.corrupt-*").Length == 1);
    // Write over a null document must REFUSE and quarantine - never overwrite with a fresh journal
    var jdir2 = Path.Combine(tmpRoot, "nulldocw-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(jdir2);
    File.WriteAllText(Path.Combine(jdir2, "journal.json"), "null");
    Check("journal Write refuses over a null document", !StubJournal.Write(jdir2, new List<JournalEntry> { new JournalEntry { OpId = "opX" } }));
    Check("journal Write quarantined the null document (nothing overwritten)", !File.Exists(Path.Combine(jdir2, "journal.json"))
        && Directory.GetFiles(jdir2, "journal.json.corrupt-*").Length == 1 && StubJournal.IsLockedOut(jdir2));
    // Resolve follows the same rule: a null document is not restorable
    var jdir3 = Path.Combine(tmpRoot, "nulldocr-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(jdir3);
    File.WriteAllText(Path.Combine(jdir3, "journal.json"), "null");
    File.WriteAllText(Path.Combine(jdir3, "journal.corruption.lock"), "x");
    Check("journal Resolve refuses a null document (lockout stands)", !StubJournal.Resolve(jdir3) && StubJournal.IsLockedOut(jdir3));
});

Test("journal Resolve reports failure when the lockout marker cannot be removed (the lockout stands)", () =>
{
    var dir = Path.Combine(tmpRoot, "resolvere-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    File.WriteAllText(Path.Combine(dir, "journal.json"), "[]");
    var marker = Path.Combine(dir, "journal.corruption.lock");
    File.WriteAllText(marker, "x");
    Check("control: resolve lifts a removable lockout", StubJournal.Resolve(dir) && !StubJournal.IsLockedOut(dir));
    File.WriteAllText(marker, "x"); // re-lock for the failure branch
    if (OperatingSystem.IsWindows())
    {
        using (new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Check("resolve FAILS while the marker cannot be deleted (Windows)", !StubJournal.Resolve(dir) && StubJournal.IsLockedOut(dir));
        }
    }
    else
    {
        // POSIX: unlink needs write permission on the DIRECTORY - drop it, restore after
        RunChmod(dir, "555");
        try { Check("resolve FAILS while the marker cannot be deleted (POSIX)", !StubJournal.Resolve(dir) && StubJournal.IsLockedOut(dir)); }
        finally { RunChmod(dir, "755"); }
    }
    void RunChmod(string path, string mode)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("chmod", mode + " '" + path + "'") { RedirectStandardError = true });
        p.WaitForExit();
    }
});

Test("A4 transient IO failure refuses for the run without quarantining (registry + journal)", () =>
{
    var data = Path.Combine(tmpRoot, "a4-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var rp = Path.Combine(data, "registry.json");
    File.WriteAllText(rp, "[]");
    // lock the file exclusively: the ctor's read fails with IOException (NOT JsonException)
    using (new FileStream(rp, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        var reg = new StubRegistry(data);
        Check("A4 LoadFailed set, not corruption", reg.LoadFailed && !reg.CorruptionDetected && reg.DestructiveOpsBlocked);
        Check("A4 nothing quarantined, no marker", Directory.GetFiles(data, "*.corrupt-*").Length == 0 && !File.Exists(Path.Combine(data, "registry.corruption.lock")));
        Check("A4 Save refused while entries unknown", !reg.Save());
    }
    Check("A4 file untouched", File.ReadAllText(rp) == "[]");
    // restart: the read succeeds again - no persistent damage
    var reg2 = new StubRegistry(data);
    Check("A4 restart reads clean", !reg2.LoadFailed && !reg2.CorruptionDetected && !reg2.DestructiveOpsBlocked);
    // journal: locked file -> refuse this run, quarantine nothing
    var jdir = Path.Combine(tmpRoot, "a4j-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(jdir);
    var jf = Path.Combine(jdir, "journal.json");
    File.WriteAllText(jf, "[]");
    using (new FileStream(jf, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        var l = StubJournal.Load(jdir, out var corrupted);
        Check("A4 journal IO failure refuses without quarantine", corrupted && l.Count == 0 && !StubJournal.IsLockedOut(jdir) && Directory.GetFiles(jdir, "*.corrupt-*").Length == 0);
    }
});

Test("A5 purge-age gate: a fresh stub is never purged; an aged (or unparseable) one is", () =>
{
    StubOnDeleteFilter.MinStubAge = TimeSpan.FromSeconds(60);
    try
    {
        var data = Path.Combine(tmpRoot, "a5-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data);
        var pth = BigFile(Path.Combine(data, "a5.mkv"), 400000);
        var item = MovieFile(pth);
        var e2 = MakeEnv(item: item, data: data);
        var id = item.Id.ToString();
        Check("A5 first delete archives", e2.Svc.StubItemCore(item).ok);
        var http = MakeHttpContext(e2.Svc, "/Items/" + item.Id, "DELETE", userId: e2.User.Id);
        var v1 = Evaluate(e2.Svc, http, id);
        Check("A5 second delete of the FRESH stub is refused, file kept", v1.Kind == "Refused" && (v1.Message ?? "").Contains("younger"), v1.Kind + " " + v1.Message);
        Check("A5 fresh stub untouched", StubFormat.Inspect(pth).IsConfirmedStub);
        // age the record past the gate -> purge verdict
        e2.Reg.Mutate(id, x => x.StubbedAt = DateTime.UtcNow.AddMinutes(-5).ToString("o"));
        Check("A5 aged stub -> Purge verdict", Evaluate(e2.Svc, http, id).Kind == "Purge");
        // unparseable stamp: no evidence of youth -> allow
        e2.Reg.Mutate(id, x => x.StubbedAt = "not-a-date");
        Check("A5 unparseable stamp is not youth evidence -> Purge", Evaluate(e2.Svc, http, id).Kind == "Purge");
    }
    finally { StubOnDeleteFilter.MinStubAge = TimeSpan.Zero; }
});

Test("A5 container: a delayed retry of a container delete never purges the fresh stubs the first delete made", () =>
{
    StubOnDeleteFilter.MinStubAge = TimeSpan.FromSeconds(60);
    try
    {
        var data = Path.Combine(tmpRoot, "a5c-" + Guid.NewGuid().ToString("N"));
        var showDir = Path.Combine(data, "Show"); Directory.CreateDirectory(showDir);
        var season = new FakeSeason(); season.Id = Guid.NewGuid(); season.Name = "Season 3"; season.Path = showDir;
        var e1 = new FakeEpisode(); e1.Id = Guid.NewGuid(); e1.Name = "E1"; e1.ParentId = season.Id;
        e1.Path = Path.Combine(showDir, "S03E01.mkv"); WriteStub(e1.Path, "opC1");
        var e2 = new FakeEpisode(); e2.Id = Guid.NewGuid(); e2.Name = "E2"; e2.ParentId = season.Id;
        e2.Path = Path.Combine(showDir, "S03E02.mkv"); WriteStub(e2.Path, "opC2");
        var children = new List<BaseItem> { e1, e2 };
        var env = MakeEnv(item: season, data: data, libOverride: (m, a) =>
        {
            if (m.Name == "GetItemList") return children;
            if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? children.FirstOrDefault(c => c.Id == g) : null;
            if (m.Name == "GetVirtualFolders") return VFs(data);
            return null;
        });
        PutEntry(env.Reg, e1.Id.ToString(), e1.Path, "stubbed", "opC1"); // FRESH stamps (UtcNow)
        PutEntry(env.Reg, e2.Id.ToString(), e2.Path, "stubbed", "opC2");
        // second delete of the season while the first delete's stubs are still fresh:
        // purge mode is vetoed, the batch is held, every stub is preserved
        var (a, al, pu, sk, fl, pp) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()), allowPurge: true);
        Check("A5c fresh container retry HELD (purged 0, kept 2, one honest skip line)", pu == 0 && a == 0 && al == 2 && sk.Count == 1 && fl.Count == 0 && sk[0].Contains("purge-age gate"),
            "pu=" + pu + " a=" + a + " al=" + al + " sk=" + string.Join("|", sk) + " fl=" + string.Join("|", fl));
        Check("A5c fresh stubs untouched", StubFormat.Inspect(e1.Path).IsConfirmedStub && StubFormat.Inspect(e2.Path).IsConfirmedStub);
        // age past the gate -> the very same retry purges
        env.Reg.Mutate(e1.Id.ToString(), x => x.StubbedAt = DateTime.UtcNow.AddMinutes(-5).ToString("o"));
        env.Reg.Mutate(e2.Id.ToString(), x => x.StubbedAt = DateTime.UtcNow.AddMinutes(-5).ToString("o"));
        var (a2, al2, pu2, sk2, fl2, pp2) = env.Svc.ArchiveContainer(season, Initiator.FromUser(env.User.Id.ToString()), allowPurge: true);
        Check("A5c aged container retry purges (2)", pu2 == 2 && a2 == 0 && al2 == 0 && fl2.Count == 0 && sk2.Count == 0,
            "pu=" + pu2 + " al=" + al2 + " fl=" + string.Join("|", fl2) + " sk=" + string.Join("|", sk2));
        Check("A5c aged stubs gone", !File.Exists(e1.Path) && !File.Exists(e2.Path));
        Check("A5c season dir preserved", Directory.Exists(showDir));
    }
    finally { StubOnDeleteFilter.MinStubAge = TimeSpan.Zero; }
});

Test("A5 purge-layer backstop: every user-initiated purge inherits the age gate; the admin API bypasses it by design", () =>
{
    StubOnDeleteFilter.MinStubAge = TimeSpan.FromSeconds(60);
    try
    {
        var data = Path.Combine(tmpRoot, "a5b-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data);
        var pth = BigFile(Path.Combine(data, "a5b.mkv"), 400000);
        var item = MovieFile(pth, "A5B");
        var pth2 = BigFile(Path.Combine(data, "a5adm.mkv"), 400000);
        var item2 = MovieFile(pth2, "A5ADM");
        var e2 = MakeEnv(item: item, data: data);
        Check("A5b first delete archives", e2.Svc.StubItemCore(item).ok);
        var id = item.Id.ToString();
        var (ok1, m1) = e2.Svc.PurgeItemForUser(id, Initiator.FromUser(e2.User.Id.ToString()));
        Check("A5b fresh USER purge refused by the backstop", !ok1 && (m1 ?? "").Contains("younger"), m1);
        Check("A5b fresh stub untouched", StubFormat.Inspect(pth).IsConfirmedStub);
        e2.Reg.Mutate(id, x => x.StubbedAt = DateTime.UtcNow.AddMinutes(-5).ToString("o"));
        var (ok2, _) = e2.Svc.PurgeItemForUser(id, Initiator.FromUser(e2.User.Id.ToString()));
        Check("A5b aged user purge proceeds", ok2);
        // the admin path (dashboard "Purge (really delete)" / API) is an explicit,
        // confirmed operator action - documented, deliberate gate bypass
        Check("A5b admin item archives", e2.Svc.StubItemCore(item2).ok);
        var (okA, mA) = e2.Svc.PurgeItem(item2.Id.ToString());
        Check("A5b admin PurgeItem purges a FRESH stub (documented bypass)", okA, mA);
    }
    finally { StubOnDeleteFilter.MinStubAge = TimeSpan.Zero; }
});

Test("A6 Seerr URL validation + the key never leaves the admin-typed URL", () =>
{
    Check("A6 http/https usable", SeerrClient.IsUsableSeerrUrl("http://seerr.test:5055") && SeerrClient.IsUsableSeerrUrl("https://Seerr.Example/"));
    Check("A6 other schemes / relative rejected", !SeerrClient.IsUsableSeerrUrl("ftp://seerr.test") && !SeerrClient.IsUsableSeerrUrl("file:///x") && !SeerrClient.IsUsableSeerrUrl("seerr.test"));
    Check("A6 userinfo rejected", !SeerrClient.IsUsableSeerrUrl("http://user:pass@seerr.test") && !SeerrClient.IsUsableSeerrUrl("https://u@seerr.test"));
    Check("A6 null/blank rejected", !SeerrClient.IsUsableSeerrUrl(null) && !SeerrClient.IsUsableSeerrUrl("   "));
    Check("A6 resolver treats unusable config as unset", SeerrClient.ResolveSeerrUrl("ftp://x", "http://hint:2", true) == "http://hint:2" && SeerrClient.ResolveSeerrUrl("http://u:p@h", null, true) == null);

    var data = Path.Combine(tmpRoot, "a6-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var mv = MovieFile(BigFile(Path.Combine(data, "a6.mkv"), 100000));
    var mi = typeof(StubService).GetMethod("SeerrClientForOps", BindingFlags.NonPublic | BindingFlags.Instance);
    // auto-discovered endpoint (Moonfin hint): the client must NOT be created with the key
    var hintDir = Path.Combine(AppContext.BaseDirectory, "configurations");
    var hintFile = Path.Combine(hintDir, "Moonfin.Server.xml");
    Directory.CreateDirectory(hintDir);
    File.WriteAllText(hintFile, "<PluginConfiguration><SeerrUrl>http://127.0.0.1:59999</SeerrUrl><SeerrEnabled>true</SeerrEnabled></PluginConfiguration>");
    try
    {
        var envH = MakeEnv(item: mv, data: data, cfg: c => { c.SeerrEnabled = true; c.SeerrUrl = ""; c.SeerrApiKey = "sk"; });
        Check("A6 auto-discovered (moonfin) endpoint never receives the key", mi.Invoke(envH.Svc, null) == null);
    }
    finally { try { File.Delete(hintFile); } catch { } }
    // typed config URL: the key flows as before
    var envC = MakeEnv(item: mv, data: data, cfg: c => { c.SeerrEnabled = true; c.SeerrUrl = "http://seerr.test"; c.SeerrApiKey = "sk"; });
    var client = (SeerrClient)mi.Invoke(envC.Svc, null);
    Check("A6 typed config URL keeps the key", client != null && client.BaseUrl == "http://seerr.test" && client.ApiKey == "sk");
});

Test("A9 excluded library without locations resolves via the folder fallback; unresolvable fails closed", () =>
{
    var data = Path.Combine(tmpRoot, "a9-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var libDir = Path.Combine(data, "Lib");
    var exclDir = Path.Combine(libDir, "Excluded"); // nested INSIDE the covered root: the classic exclusion-wins case
    Directory.CreateDirectory(exclDir);
    var mv = MovieFile(BigFile(Path.Combine(exclDir, "x.mkv"), 100000));
    var exclId = Guid.NewGuid();
    var coveredId = Guid.NewGuid();
    var folder = new Folder(); folder.Id = exclId; folder.Path = exclDir;
    List<MediaBrowser.Model.Entities.VirtualFolderInfo> VFs2() => new()
    {
        new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = coveredId.ToString(), Name = "Covered", Locations = new[] { libDir } },
        new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = exclId.ToString(), Name = "Excluded", Locations = Array.Empty<string>() },
    };
    var env = MakeEnv(item: mv, data: data, cfg: c => { c.UseLibrarySelection = true; c.ExcludedLibraryIds = exclId.ToString(); },
        libOverride: (m, a) =>
        {
            if (m.Name == "GetVirtualFolders") return VFs2();
            if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == exclId ? (object)folder : g == mv.Id ? mv : null) : null;
            return null;
        });
    var http = MakeHttpContext(env.Svc, "/Items/" + mv.Id, "DELETE", userId: env.User.Id);
    Check("A9 nested excluded library (folder fallback) wins -> OutOfScope", Evaluate(env.Svc, http, mv.Id.ToString()).Kind == "NotApplicable");
    // control: without the exclusion the same nested path is in scope (explicit cfg:
    // Plugin.Config is global - the env above leaked its exclusion in)
    var env0 = MakeEnv(item: mv, data: data, cfg: c => { c.UseLibrarySelection = true; c.ExcludedLibraryIds = ""; },
        libOverride: (m, a) =>
        {
            if (m.Name == "GetVirtualFolders") return VFs2();
            if (m.Name == "GetItemById") return a.Length > 0 && a[0] is Guid g ? (g == exclId ? (object)folder : g == mv.Id ? mv : null) : null;
            return null;
        });
    var http0 = MakeHttpContext(env0.Svc, "/Items/" + mv.Id, "DELETE", userId: env0.User.Id);
    Check("A9 control: nested path without exclusion is in scope", Evaluate(env0.Svc, http0, mv.Id.ToString()).Kind == "Stub");
    // unresolvable exclusion (no locations, no folder) -> fail closed
    var env2 = MakeEnv(item: mv, data: data, cfg: c => { c.UseLibrarySelection = true; c.ExcludedLibraryIds = exclId.ToString(); },
        libOverride: (m, a) => m.Name == "GetVirtualFolders" ? VFs2()
            : m.Name == "GetItemById" && a.Length > 0 && a[0] is Guid g && g == mv.Id ? mv : null);
    var http2 = MakeHttpContext(env2.Svc, "/Items/" + mv.Id, "DELETE", userId: env2.User.Id);
    Check("A9 unresolvable exclusion fails closed (Indeterminate)", Evaluate(env2.Svc, http2, mv.Id.ToString()).Kind == "Indeterminate");
});

Test("A11/A13/B3/B14 pins: config escaping, CI triggers+timeouts, POSIX paths, missing-file inspect", () =>
{
    string html = FindConfigPage();
    Check("A11 aodEsc escapes single quotes", html != null && html.Contains(".replace(/'/g, '&#39;')"));
    // A11 (review hardening): entity escaping alone cannot protect an onclick string
    // literal - the HTML parser decodes &#39; back to a quote before the handler is
    // compiled - so row actions must carry data attributes + one delegated listener.
    Check("A11 row actions use data attributes + delegation (no inline JS interpolation)",
        html != null && !html.Contains("onclick=\"aodAct(")
        && html.Contains("data-aod-act=\"ArchiveOnDelete/") && html.Contains("data-item-id=\"' + id + '\"")
        && html.Contains("closest('[data-aod-act]')") && html.Contains("getAttribute('data-item-id')"));
    string repoFile(string rel)
    {
        var d = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && d != null; i++) { var c = Path.Combine(d, rel); if (File.Exists(c)) return File.ReadAllText(c); d = Path.GetDirectoryName(d); }
        return null;
    }
    var ci = repoFile(".github/workflows/ci.yml");
    Check("A13 ci.yml found", ci != null);
    Check("A13 test branch triggers push+PR", ci != null && System.Text.RegularExpressions.Regex.Matches(ci, @"branches: \[main, test\]").Count == 2);
    Check("A13 job timeouts set", ci != null && ci.Contains("timeout-minutes: 15") && ci.Contains("timeout-minutes: 30"));
    Check("B3 ci.yml zip glob is POSIX-safe", ci != null && ci.Contains("dist/*.zip") && !ci.Contains("dist\\*.zip"));
    var build = repoFile("build.ps1");
    Check("B3 build.ps1 path literals are POSIX-safe", build != null && build.Contains("'bin/Release/net10.0/") && build.Contains("'licenses/GPL-3.0.txt'") && !build.Contains("'bin\\Release") && !build.Contains("'licenses\\"));
    // A14: a missing file is Ambiguous - never "definitely real" (IsDefinitelyReal contract)
    var data = Path.Combine(tmpRoot, "a14-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var missing = Path.Combine(data, "nope.mkv");
    var insp = StubFormat.Inspect(missing);
    Check("A14 missing file inspects Ambiguous", insp.Kind == StubFormat.Kind.Ambiguous && !insp.IsConfirmedStub);
});

Test("B1 the Series child query carries Recursive (consistency with the AncestorIds branch)", () =>
{
    var data = Path.Combine(tmpRoot, "b1-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var s = new FakeSeries(); s.Id = Guid.NewGuid(); s.Name = "Show"; s.Path = Path.Combine(data, "Show");
    Directory.CreateDirectory(s.Path);
    InternalItemsQuery captured = null;
    var env = MakeEnv(item: s, data: data,
        libOverride: (m, a) =>
        {
            if (m.Name == "GetItemList") { captured = a[0] as InternalItemsQuery; return new List<BaseItem>(); }
            return null;
        });
    env.Svc.HasRestoredDescendant(s);
    Check("B1 Series query uses AncestorIds + Recursive", captured != null && captured.Recursive && captured.AncestorIds != null && captured.AncestorIds.Length == 1 && captured.AncestorIds[0] == s.Id,
        "recursive=" + captured?.Recursive + " anc=" + (captured?.AncestorIds == null ? "null" : captured.AncestorIds.Length.ToString()));
});

Test("A10 one bad entry never kills a pass: Reconcile (probe throws) + SelfHeal (container lookup throws)", () =>
{
    // Reconcile branch 2: a throwing probe on ONE entry must skip just that entry.
    var data = Path.Combine(tmpRoot, "a10-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var reg = new StubRegistry(data);
    var badPath = Path.Combine(data, "bad.mkv");
    var goodPath = BigFile(Path.Combine(data, "good.mkv"), 200000); // a definitely-real file
    PutEntry(reg, Guid.NewGuid().ToString(), badPath, "missing", "op-bad");
    var goodId = Guid.NewGuid().ToString();
    PutEntry(reg, goodId, goodPath, "missing", "op-good");
    var env = MakeEnv(data: data, reg: reg);
    var prevSeam = ArchiveFileProbe.TestSeam;
    try
    {
        ArchiveFileProbe.TestSeam = p => p == badPath ? throw new IOException("probe boom") : ArchiveFileProbe.ProbeReal(p);
        env.Svc.Reconcile(); // must not throw
        Check("A10 good entry still reconciled to restored", EntryState(reg, goodPath) == "restored", EntryState(reg, goodPath) ?? "null");
        Check("A10 bad entry untouched (still missing)", EntryState(reg, badPath) == "missing", EntryState(reg, badPath) ?? "null");
    }
    finally { ArchiveFileProbe.TestSeam = prevSeam; }

    // SelfHealContainers: a throwing GetItemById on ONE container must not stop the pass.
    var data2 = Path.Combine(tmpRoot, "a10b-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data2);
    var reg2 = new StubRegistry(data2);
    var s1 = Guid.NewGuid(); var s2 = Guid.NewGuid();
    var ep1 = new FakeEpisode { Id = Guid.NewGuid(), SeriesId = s1 };
    var ep2 = new FakeEpisode { Id = Guid.NewGuid(), SeriesId = s2 };
    PutEntry(reg2, ep1.Id.ToString(), Path.Combine(data2, "e1.mkv"), "stubbed", "op1");
    PutEntry(reg2, ep2.Id.ToString(), Path.Combine(data2, "e2.mkv"), "stubbed", "op2");
    var queried = new List<string>();
    var env2 = MakeEnv(data: data2, reg: reg2, libOverride: (m, a) =>
    {
        if (m.Name != "GetItemById" || a.Length == 0 || a[0] is not Guid g) return null;
        queried.Add(g.ToString());
        if (g == s1) throw new IOException("container boom");
        return g == ep1.Id ? ep1 : g == ep2.Id ? ep2 : g == s2 ? new FakeSeries { Id = s2, Name = "Show2" } : null;
    });
    _ = env2.Svc; // ctor ran Reconcile + SelfHeal
    Check("A10 self-heal queried BOTH containers despite the first throwing",
        queried.Contains(s1.ToString()) && queried.Contains(s2.ToString()),
        "queried=" + string.Join(",", queried.Select(x => x.Substring(0, 8))));
});

Test("A8 failed candidate-build version is throttled (text pin: RR9 pins the shared window backoff)", () =>
{
    // The failed-build catch in TryBuildCandidateSet is defensive: on .NET 10 no data
    // reachable through the registry makes Path.GetDirectoryName/Normalize throw (probe
    // verified: embedded nulls do not throw), so there is no honest way to drive it
    // without a new production seam. RR9 already pins the mechanism A8 reuses (failed
    // attempt backs the retry off to the next window, no registry mutation). This pin
    // keeps the _failedVersion hot-path + under-lock checks from being silently removed.
    string src = null;
    var d = AppContext.BaseDirectory;
    for (int i = 0; i < 8 && d != null; i++)
    {
        var c = Path.Combine(d, "ResidueIgnoreRule.cs");
        if (File.Exists(c)) { src = File.ReadAllText(c); break; }
        d = Path.GetDirectoryName(d);
    }
    Check("A8 source found", src != null);
    Check("A8 failed-version stamp honored on the hot path AND under the lock",
        src != null && System.Text.RegularExpressions.Regex.Matches(src, @"Volatile\.Read\(ref _failedVersion\) == version").Count == 2
        && src.Contains("Volatile.Write(ref _failedVersion, version)"));
});

Console.WriteLine($"=== {pass} passed, {fail} failed ===");
if (failures.Count > 0) Console.WriteLine("failed: " + string.Join(" | ", failures));
return fail == 0 ? 0 : 1;

// ============ types ============
class Env
{
    public StubService Svc;
    public StubRegistry Reg;
    public string Data;
    public ISessionManager Sessions;
    public User User = HU.NewUser();
    public List<User> Users = new(); // every registered principal (User first) - multi-user fidelity
    public Func<string, bool> Sees = _ => true;
}
class EventFiringStubService : StubService
{
    // Jellyfin's LibraryManager raises ItemUpdated INLINE from UpdateToRepositoryAsync -
    // this reproduces that (persist deferred by default = the retry scenario) so the
    // re-entrancy guards are exercised exactly like production. Flip Result to let the
    // retry stick while the inline events keep firing.
    public Action<BaseItem> OnPersist;
    public int PersistCount;
    public bool Result;
    public EventFiringStubService(ILibraryManager lib, IUserDataManager ud, IUserManager users, StubRegistry reg, ISessionManager sessions, ILogger<StubService> log)
        : base(lib, ud, users, reg, sessions, log) { }
    protected override bool PersistItem(BaseItem item) { PersistCount++; OnPersist?.Invoke(item); return Result; }
}

class TestStubService : StubService
{
    // Pinned via a static BEFORE construction: the base constructor runs Reconcile, and a
    // persist pinned only in the derived ctor body would not be visible there yet.
    public static bool? PersistPinned;
    public TestStubService(ILibraryManager lib, IUserDataManager ud, IUserManager users, StubRegistry reg, ISessionManager sessions, ILogger<StubService> log, bool persist)
        : base(lib, ud, users, reg, sessions, log) { }
    protected override bool PersistItem(BaseItem item) => PersistPinned ?? base.PersistItem(item);
}

/// <summary>Reproduces Jellyfin's CROSS-THREAD ItemUpdated delivery: UpdateItemsAsync is
/// async, so the raise can run on a thread-pool continuation instead of the caller's
/// thread (the PrMeta hang mechanism). Every persist fires the captured handler on a pool
/// thread and waits for it to return; a handler that blocks on a gate held by the calling
/// thread can never finish, and the wait times out -> DeadlockDetected.</summary>
class CrossThreadFiringStubService : StubService
{
    public EventHandler<ItemChangeEventArgs> Captured;
    public bool DeadlockDetected;
    public int CrossThreadFires;
    public bool Result = true;
    public CrossThreadFiringStubService(ILibraryManager lib, IUserDataManager ud, IUserManager users, StubRegistry reg, ISessionManager sessions, ILogger<StubService> log)
        : base(lib, ud, users, reg, sessions, log) { }
    protected override bool PersistItem(BaseItem item)
    {
        var cap = Captured;
        if (cap == null) return Result;
        CrossThreadFires++;
        var done = new System.Threading.ManualResetEventSlim(false);
        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
        {
            try { cap(null, new ItemChangeEventArgs { Item = item }); }
            finally { done.Set(); }
        });
        if (!done.Wait(5000)) DeadlockDetected = true; // the handler never completed: circular wait
        return Result;
    }
}

/// <summary>A persist that blocks on a test-controlled signal WHILE THE CALLER HOLDS ITS
/// GATE (the command-side half of the DL3 interleave: a gate held across a blocking wait).
/// Block=false -> plain Result passthrough (the constructor's Reconcile and the archive
/// flow run unblocked).</summary>
class BlockingPersistStubService : StubService
{
    public bool Block;
    public System.Threading.ManualResetEventSlim Release;
    public System.Threading.ManualResetEventSlim InPersist;
    public bool Result = true;
    private int _blockArmed;
    public BlockingPersistStubService(ILibraryManager lib, IUserDataManager ud, IUserManager users, StubRegistry reg, ISessionManager sessions, ILogger<StubService> log)
        : base(lib, ud, users, reg, sessions, log) { }
    protected override bool PersistItem(BaseItem item)
    {
        // Block AT MOST ONE persist - the first after Block flips. A restore handler
        // fired under the same contention must still run its OWN leaf/container strip
        // persists through (CONT13/14); only the command-side persist is meant to stall.
        if (Block && Release != null && System.Threading.Interlocked.CompareExchange(ref _blockArmed, 1, 0) == 0)
        { InPersist?.Set(); Release.Wait(); }
        return Result;
    }
}
sealed class TestActionDescriptor : Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor { }

class Handler : DispatchProxy
{
    public Func<MethodInfo, object[], object> Fn;
    protected override object Invoke(MethodInfo targetMethod, object[] args) => Fn?.Invoke(targetMethod, args);
}
// PRODUCTION DEFAULT: metadata persistence succeeds. The real BaseItem
// UpdateToRepositoryAsync needs Jellyfin's repository infrastructure and throws in this
// harness - without the override every ApplyMarkers persist "failed" and RP1/RP3/RP8
// counted attempts instead of confirmed repairs. Rejection scenarios opt in explicitly
// (TestStubService persistResult:false overrides PersistItem itself).
class FakeMovie : Movie
{
    public bool CanDeleteResult = true;
    public bool CanDeleteThrows;
    public override bool CanDelete(User user)
    {
        if (CanDeleteThrows) throw new InvalidOperationException("probe boom");
        return CanDeleteResult;
    }
    public override System.Threading.Tasks.Task UpdateToRepositoryAsync(MediaBrowser.Controller.Library.ItemUpdateType updateType, System.Threading.CancellationToken cancellationToken)
        => System.Threading.Tasks.Task.CompletedTask;
}
class FakeEpisode : Episode
{
    public bool CanDeleteResult = true;
    public bool CanDeleteThrows;
    public override bool CanDelete(User user)
    {
        if (CanDeleteThrows) throw new InvalidOperationException("CanDelete probe boom");
        return CanDeleteResult;
    }
    public override System.Threading.Tasks.Task UpdateToRepositoryAsync(MediaBrowser.Controller.Library.ItemUpdateType updateType, System.Threading.CancellationToken cancellationToken)
        => System.Threading.Tasks.Task.CompletedTask;
}
class FakeSeries : Series
{
    public bool CanDeleteResult = true;
    public override bool CanDelete(User user) => CanDeleteResult;
    public override System.Threading.Tasks.Task UpdateToRepositoryAsync(MediaBrowser.Controller.Library.ItemUpdateType updateType, System.Threading.CancellationToken cancellationToken)
        => System.Threading.Tasks.Task.CompletedTask;
}
class FakeSeason : Season
{
    public bool CanDeleteResult = true;
    public override bool CanDelete(User user) => CanDeleteResult;
    public override System.Threading.Tasks.Task UpdateToRepositoryAsync(MediaBrowser.Controller.Library.ItemUpdateType updateType, System.Threading.CancellationToken cancellationToken)
        => System.Threading.Tasks.Task.CompletedTask;
}
class FailAfterSave : StubRegistry
{
    public int SaveCalls;
    public int FailFrom = int.MaxValue;
    public FailAfterSave(string dir) : base(dir) { }
    public override bool Save() { SaveCalls++; return SaveCalls >= FailFrom ? false : base.Save(); }
}
static class WinPaths
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    public static extern uint GetShortPathName(string lpszLongPath, System.Text.StringBuilder lpszShortPath, uint cchBuffer);
}
// UpdateToRepositoryAsync overrides mirror the Movie family: the real BaseItem needs
// Jellyfin's repository infrastructure and throws in this harness - without the override
// every persist on these types "failed" and the video/audio persist-success path had zero
// positive coverage (audit theoretical a3).
class FakeVideo : MediaBrowser.Controller.Entities.Video
{
    public bool CanDeleteResult = true;
    public override bool CanDelete(User user) => CanDeleteResult;
    public override System.Threading.Tasks.Task UpdateToRepositoryAsync(MediaBrowser.Controller.Library.ItemUpdateType updateType, System.Threading.CancellationToken cancellationToken)
        => System.Threading.Tasks.Task.CompletedTask;
}
class FakeAudio : MediaBrowser.Controller.Entities.Audio.Audio
{
    public bool CanDeleteResult = true;
    public override bool CanDelete(User user) => CanDeleteResult;
    public override System.Threading.Tasks.Task UpdateToRepositoryAsync(MediaBrowser.Controller.Library.ItemUpdateType updateType, System.Threading.CancellationToken cancellationToken)
        => System.Threading.Tasks.Task.CompletedTask;
}
class TestQueryFeature : IQueryFeature
{
    private readonly QueryCollection _q;
    public TestQueryFeature(Dictionary<string, StringValues> d) => _q = new QueryCollection(d);
    public IQueryCollection Query { get => _q; set { } }
}
class MapProvider : IServiceProvider
{
    private readonly Dictionary<Type, object> _m = new();
    public MapProvider Map(Type t, object v) { _m[t] = v; return this; }
    public object GetService(Type t) => _m.TryGetValue(t, out var v) ? v : null;
}
class VerdictBox
{
    private readonly object _v;
    public VerdictBox(object v) => _v = v;
    public string Kind => _v.GetType().GetField("Kind").GetValue(_v).ToString();
    public string Message => (string)_v.GetType().GetField("Message").GetValue(_v);
    public string Name => (string)_v.GetType().GetField("Name").GetValue(_v);
    public string Path => (string)_v.GetType().GetField("Path").GetValue(_v);
}
static class Helpers
{
    public static void PropSet(object o, string name, object val)
    {
        for (var ty = o.GetType(); ty != null; ty = ty.BaseType)
        {
            var pi = ty.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (pi != null) { pi.SetValue(o, val); return; }
        }
        throw new InvalidOperationException("prop not found: " + name + " on " + o.GetType().FullName);
    }
    public static readonly Type UserDataT = typeof(MediaBrowser.Controller.Library.IUserDataManager)
        .GetMethods().First(m => m.Name == "GetUserData").ReturnType;
    public static User NewUser(string name = "tester")
    {
        var u = (User)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(User));
        PropSet(u, "Id", Guid.NewGuid());
        u.Username = name;
        return u;
    }
    public static object NewUserData(bool played)
    {
        var o = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(UserDataT);
        UserDataT.GetProperty("Played")?.SetValue(o, played);
        if (played) UserDataT.GetProperty("LastPlayedDate")?.SetValue(o, DateTime.UtcNow.AddHours(-3));
        return o;
    }
    // query-fidelity pool helpers (MakeEnv items: mode): type mapping + generic
    // parent-chain ancestor walk (no hand-rolled per-fixture special cases).
    public static Jellyfin.Data.Enums.BaseItemKind KindOfQ(BaseItem i)
        => i is MediaBrowser.Controller.Entities.Movies.Movie ? Jellyfin.Data.Enums.BaseItemKind.Movie
         : i is MediaBrowser.Controller.Entities.TV.Episode ? Jellyfin.Data.Enums.BaseItemKind.Episode
         : i is MediaBrowser.Controller.Entities.TV.Series ? Jellyfin.Data.Enums.BaseItemKind.Series
         : i is MediaBrowser.Controller.Entities.TV.Season ? Jellyfin.Data.Enums.BaseItemKind.Season
         : i is MediaBrowser.Controller.Entities.Audio.Audio ? Jellyfin.Data.Enums.BaseItemKind.Audio
         : i is MediaBrowser.Controller.Entities.Video ? Jellyfin.Data.Enums.BaseItemKind.Video
         : Jellyfin.Data.Enums.BaseItemKind.Folder;
    public static List<Guid> AncsQ(BaseItem i, List<BaseItem> pool)
    {
        var res = new List<Guid>();
        var p = i.ParentId;
        for (var d = 0; d < 8 && p != Guid.Empty; d++)
        {
            var parent = pool.FirstOrDefault(x => x.Id == p);
            if (parent == null) break;
            res.Add(p);
            p = parent.ParentId;
        }
        return res;
    }
}

class ThrowingImageInfosMovie : FakeMovie
{
    public bool Throw;
    public override MediaBrowser.Controller.Entities.ItemImageInfo[] ImageInfos { get => Throw ? throw new InvalidOperationException("boom") : base.ImageInfos; set => base.ImageInfos = value; }
}
