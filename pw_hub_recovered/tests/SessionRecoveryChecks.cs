using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Pw.Hub.Abstractions;
using Pw.Hub.Infrastructure.Logging;
using Pw.Hub.Models;
using Pw.Hub.Services;

internal static class SessionRecoveryChecks
{
	private static void Assert(bool condition, string scenario)
	{
		if (!condition)
			throw new Exception(scenario);
	}

	private static Cookie[] Snapshot(string value) =>
		[new Cookie { Name = "test", Domain = ".pwonline.ru", Path = "/", IsSession = true, Value = value }];

	public static async Task Main()
	{
		string root = Directory.CreateTempSubdirectory("pw-session-checks-").FullName;
		Log.Initialize(new LoggerConfig { LogsDirectory = root });
		try
		{
			CheckProfile(root);
			CheckBackups(root);
			await CheckRecovery(root);
			await CheckScriptProfile(root);
			await CheckDelayedSignIn(root);
			await CheckSessionDiagnostics(root);
			CheckPromoScripts();
			Assert(PwNavigationPolicy.IsLogoutUrl("https://pwonline.ru/?do=logout"), "logout query");
			Assert(PwNavigationPolicy.IsLogoutUrl("https://pwonline.ru/logout.php"), "logout path");
			Assert(!PwNavigationPolicy.IsLogoutUrl("https://pwonline.ru/?next=logout"), "unrelated query");
			Console.WriteLine("Session checks passed.");
		}
		finally
		{
			Log.Shutdown();
			Directory.Delete(root, true);
		}
	}

	private static async Task CheckSessionDiagnostics(string root)
	{
		async Task Simulate(string id, int status)
		{
			var account = new Account { Id = id, Name = "private-name", SiteId = "private-login" };
			using var scope = SessionDiagnostics.Begin(id, "скрипт");
			var backups = new SessionBackups(account, root);
			// A repeated identical snapshot is intentionally skipped by SessionBackups.
			Cookie cookie = Snapshot("private-value-" + Guid.NewGuid())[0];
			cookie.Name = "private-cookie";
			cookie.Path = "/pin/private-code";
			await Task.Run(() => backups.Save([cookie], false));
			try
			{
				var browser = new FakeBrowser { Refusal = status, ProfileSiteId = "private-wrong" };
				await new AccountManager(browser).OpenProfileAsync(account, backups);
				throw new Exception("Expected site refusal");
			}
			catch (SiteRefusalException) { }
		}

		await Task.WhenAll(Simulate("private-id-a", 403), Simulate("private-id-b", 429));
		await Simulate("private-id-a", 403);
		Assert(!Log.CaptureContext().ContainsKey("profile"), "session context leaked");
		Log.Shutdown();
		string[] lines = Directory.GetFiles(root, "*.jsonl").SelectMany(File.ReadLines).ToArray();
		Assert(!lines.Any(line => line.Contains("private-")), "sensitive session data logged");
		var contexts = lines.Select(line => JsonSerializer.Deserialize<LogEntry>(line, JsonSerializerOptions.Web).Context)
			.Where(ctx => ctx.ContainsKey("checkId")).ToArray();
		var checks = contexts.GroupBy(ctx => ctx["checkId"].ToString()).ToArray();
		Assert(checks.Length == 3, "unique check per operation");
		Assert(contexts.Select(ctx => ctx["profile"].ToString()).Distinct().Count() == 2, "stable profile keys");
		foreach (var check in checks)
		{
			Assert(check.Select(ctx => ctx["profile"].ToString()).Distinct().Count() == 1, "parallel profile isolation");
			Assert(check.Any(ctx => ctx.ContainsKey("profileCreated")), "profile state logged");
			Assert(check.Any(ctx => ctx.TryGetValue("sessionCookies", out var count) && count.ToString() == "1"),
				"cookie counts logged without values");
			Assert(check.Any(ctx => ctx.TryGetValue("httpStatus", out var code) && code.ToString() is "403" or "429"),
				"refusal logged");
		}
	}

	private static void CheckProfile(string root)
	{
		string folder = Path.Combine(root, "profile");
		string network = Path.Combine(folder, "EBWebView", "Default", "Network");
		Directory.CreateDirectory(network);
		string settings = Path.Combine(folder, "EBWebView", "Local State");
		string database = Path.Combine(network, "Cookies");
		File.WriteAllText(settings, "{}");
		File.WriteAllBytes(database, "SQLite format 3\0"u8.ToArray());
		ProfileHealth.Check(folder);
		foreach (string path in new[] { database, settings })
		{
			byte[] original = File.ReadAllBytes(path);
			File.WriteAllText(path, "broken");
			try
			{
				ProfileHealth.Check(folder);
				throw new Exception("Corrupt file accepted");
			}
			catch (InvalidDataException)
			{
				Assert(File.ReadAllText(path) == "broken", "profile contents preserved");
			}
			File.WriteAllBytes(path, original);
		}
	}

	private static void CheckBackups(string root)
	{
		var account = new Account { SiteId = "expected" };
		var backups = new SessionBackups(account, root);
		foreach (string value in new[] { "one", "two", "three", "four", "four", "three" })
			backups.Save(Snapshot(value), false);
		Assert(backups.Candidates().Select(c => c.Single().Value).SequenceEqual(new[] { "three", "four", "two" }),
			"distinct snapshots, newest first");
		string dir = Path.Combine(root, "History", account.Id);
		string[] files = Directory.GetFiles(dir, "*.dpapi");
		Assert(files.Length == 3, "bounded history");
		var rebound = new Account { Id = account.Id, SiteId = "different" };
		Assert(new SessionBackups(rebound, root).Candidates().Count == 0, "account binding");
		File.WriteAllText(files.OrderByDescending(f => f, StringComparer.Ordinal).First(), "broken");
		Assert(backups.Candidates().Count == 2, "damaged backup skipped");
		backups.MarkSignedOut();
		backups.Save(Snapshot("stale"), false);
		Assert(File.Exists(Path.Combine(dir, "signed-out")) && new SessionBackups(account, root).Candidates().Count == 0,
			"logout survives ordinary saves");
		backups.Save(Snapshot("fresh"), true);
		Assert(!backups.IsSignedOut && backups.Candidates()[0][0].Value == "fresh", "verified new login");

		var old = new Account { SiteId = "legacy" };
		Cookie expired = Snapshot("expired")[0];
		expired.IsSession = false;
		expired.Expires = DateTime.UtcNow.AddDays(-1);
		Cookie unrelated = Snapshot("unrelated")[0];
		unrelated.Domain = "pwonline.ru.example.org";
		File.WriteAllBytes(Path.Combine(root, old.Id + ".json"),
			JsonSerializer.SerializeToUtf8Bytes(new[] { expired, unrelated, Snapshot("valid")[0] }));
		Assert(new SessionBackups(old, root).Candidates().Single().Single().Value == "valid", "legacy filtering");
	}

	private static async Task CheckRecovery(string root)
	{
		var account = new Account { SiteId = "expected" };
		var backups = new SessionBackups(account, root);
		backups.Save(Snapshot("expected"), false);
		backups.Save(Snapshot("guest"), false);
		var browser = new FakeBrowser();
		var manager = new AccountManager(browser);
		Assert(await manager.VerifyOrRestoreAsync(account, backups), "fallback to older valid snapshot");
		Assert(browser.Writes.SequenceEqual(new[] { "guest", "expected" }), "attempt order");
		Assert(await manager.VerifyOrRestoreAsync(account, backups) && browser.Writes.Count == 2, "live session first");

		backups.Save(Snapshot("other"), false);
		browser = new FakeBrowser();
		manager = new AccountManager(browser);
		Assert(!await manager.VerifyOrRestoreAsync(account, backups), "reject wrong account");
		Assert(browser.Writes.SequenceEqual(new[] { "other", "original" }), "rollback on mismatch");
		Assert(!await manager.VerifyOrRestoreAsync(account, backups) && browser.Writes.Count == 2, "retry cooldown");

		browser = new FakeBrowser { FailOnce = true };
		try
		{
			await new AccountManager(browser).VerifyOrRestoreAsync(account, backups);
			throw new Exception("Navigation error ignored");
		}
		catch (IOException)
		{
			Assert(browser.Writes.SequenceEqual(new[] { "other", "original" }), "rollback on network failure");
		}
		foreach (int status in new[] { 403, 429 })
		{
			browser = new FakeBrowser { Refusal = status };
			try
			{
				await new AccountManager(browser).VerifyOrRestoreAsync(account, backups);
				throw new Exception("Site refusal ignored");
			}
			catch (SiteRefusalException ex)
			{
				Assert(ex.Status == status && browser.Requests == 1, "no retry after refusal");
				Assert(browser.Writes.SequenceEqual(new[] { "other", "original" }), "restore profile on refusal");
			}
		}
		backups.MarkSignedOut();
		browser = new FakeBrowser();
		Assert(!await new AccountManager(browser).VerifyOrRestoreAsync(account, backups)
			&& browser.Writes.Count == 0, "no automatic sign-in after logout");
	}

	private static async Task CheckScriptProfile(string root)
	{
		var account = new Account { SiteId = "expected" };
		var browser = new FakeBrowser();
		var manager = new AccountManager(browser);
		foreach (string siteId in new[] { "expected", "other", "" })
		{
			browser.ProfileSiteId = siteId;
			bool verified = await manager.OpenProfileAsync(account, new SessionBackups(account, root));
			Assert(verified == (siteId == account.SiteId), "only accept the requested account");
			Assert(browser.ProfileId == account.Id && browser.Writes.Count == 0, "reuse persistent profile");
		}
	}

	private static async Task CheckDelayedSignIn(string root)
	{
		var account = new Account { SiteId = "expected" };
		var backups = new SessionBackups(account, root);
		backups.Save(Snapshot("expected"), false);
		var delayed = new FakeBrowser { Refusal = 403, ProfileSiteId = "expected", PendingReads = 2 };
		Assert(await new AccountManager(delayed).OpenProfileAsync(account, backups), "late sign-in accepted");
		Assert(delayed.Reads == 3 && delayed.Requests == 1 && delayed.Writes.Count == 0,
			"observe the current document without retry or backup replacement");

		async Task ExpectRefusal(FakeBrowser browser, int expectedMinReads)
		{
			try
			{
				await new AccountManager(browser).OpenProfileAsync(account, backups);
				throw new Exception("Unverified profile accepted");
			}
			catch (SiteRefusalException ex)
			{
				Assert(ex.Status == browser.Refusal && browser.Requests == 1 && browser.Writes.Count == 0,
					"preserve HTTP refusal and original cookies");
				Assert(expectedMinReads == 0 ? browser.Reads == 0 : browser.Reads >= expectedMinReads,
					"only poll eligible profiles");
			}
		}

		await ExpectRefusal(new FakeBrowser { Refusal = 403, ProfileSiteId = "other" }, 1);
		await ExpectRefusal(new FakeBrowser { Refusal = 429, ProfileSiteId = "expected" }, 0);
		await ExpectRefusal(new FakeBrowser { Refusal = 403, Source = new("https://example.org/") }, 0);
		await ExpectRefusal(new FakeBrowser { Refusal = 403, ProfileSiteId = "" }, 2);
		backups.MarkSignedOut();
		await ExpectRefusal(new FakeBrowser { Refusal = 403, ProfileSiteId = "expected" }, 0);
	}

	private static void CheckPromoScripts()
	{
		foreach (string script in new[] { "apply_promo_code.lua", "apply_promo_code_parallel.lua" })
		foreach (var (verified, loaded) in new[] { (false, false), (true, false), (true, true) })
		{
			using var lua = new NLua.Lua();
			lua.State.Encoding = System.Text.Encoding.UTF8;
			lua["verified"] = verified;
			lua["loaded"] = loaded;
			lua.DoString("""
				args = { Accounts = {{Id='test'}}, PromoCode='TEST', ['промокод']='TEST' }
				queue, changes, visits, waits = {}, 0, 0, 0
				function later(cb, value) table.insert(queue, function() cb(value) end) end
				function DelayCb(ms, cb) later(cb, true) end
				function Print() end
				function ReportProgressMsg() end
				function Complete() done = true end
				function Account_GetAccountsCb(cb) later(cb, args.Accounts) end
				function Account_ChangeAccountCb(id, cb)
				  assert(id == 'test')
				  changes = changes + 1
				  later(cb, verified)
				end
				function Browser_NavigateCb(url, cb)
				  assert(url == 'https://pwonline.ru/pin.php' or url == 'https://pwonline.ru/pin/TEST')
				  visits = visits + 1
				  later(cb, loaded)
				end
				function Browser_WaitForElementCb(sel, ms, cb)
				  assert(sel == '.pin_input > input' or sel == '.pin_code_input')
				  waits = waits + 1
				  later(cb, false)
				end
				function BrowserV2_Create(opts, cb) later(cb, 1) end
				function BrowserV2_Close(h, cb) later(cb, true) end
				function BrowserV2_ChangeAccount(h, ...) Account_ChangeAccountCb(...) end
				function BrowserV2_Navigate(h, ...) Browser_NavigateCb(...) end
				function BrowserV2_WaitForElement(h, ...) Browser_WaitForElementCb(...) end
				""");
			lua.DoString(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Scripts", script)));
			lua.DoString("""
				for i=1,30 do
				  if #queue == 0 then break end
				  table.remove(queue, 1)()
				end
				assert(done and changes == 1)
				assert(visits == (verified and 1 or 0))
				assert(waits == (verified and loaded and 1 or 0))
				""");
		}
	}

	private sealed class FakeBrowser : IBrowser
	{
		private string _siteId = "";
		public string ProfileId;
		public string ProfileSiteId;
		public bool FailOnce;
		public int Refusal;
		public int Requests;
		public readonly List<string> Writes = new();
		public Uri Source { get; init; } = new("https://pwonline.ru/");
		public bool CurrentProfileWasCreated => false;
		public int PendingReads;
		public int Reads;
		public Task<string> ExecuteScriptAsync(string script)
		{
			if (!script.Contains("document.readyState"))
				return Task.FromResult(_siteId);
			Reads++;
			return Task.FromResult(Reads <= PendingReads ? "null" : ProfileSiteId);
		}
		public Task<bool> ElementExistsAsync(string selector) => Task.FromResult(selector == ".main_menu" || _siteId != "");
		public Task<bool> WaitForElementExistsAsync(string selector, int timeoutMs = 5000) => ElementExistsAsync(selector);
		public Task<Cookie[]> GetCookiesAsync() => Task.FromResult(Snapshot(Writes.LastOrDefault() ?? "original"));
		public Task ReplacePwCookiesAsync(Cookie[] cookies)
		{
			Writes.Add(cookies.Single().Value);
			return Task.CompletedTask;
		}
		public Task NavigateAndWaitAsync(string url)
		{
			Requests++;
			if (Refusal != 0)
				throw new SiteRefusalException(Refusal);
			if (FailOnce)
			{
				FailOnce = false;
				throw new IOException();
			}
			_siteId = Writes.Count == 0 ? ProfileSiteId : Writes.Last() is "guest" or "original" ? "" : Writes.Last();
			return Task.CompletedTask;
		}
		public Task NavigateAsync(string url) => throw new NotSupportedException();
		public Task ReloadAsync() => throw new NotSupportedException();
		public Task ImportCookiesAsync(Cookie[] cookies) => throw new NotSupportedException();
		public Task CreateNewSessionAsync(BrowserSessionIsolationMode? overrideMode, string? persistentProfileId)
		{
			Assert(overrideMode == BrowserSessionIsolationMode.SeparateProfile, "separate account profile");
			ProfileId = persistentProfileId;
			return Task.CompletedTask;
		}
	}
}
