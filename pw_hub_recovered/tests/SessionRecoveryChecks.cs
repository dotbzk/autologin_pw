using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Pw.Hub.Abstractions;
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
		try
		{
			CheckProfile(root);
			CheckBackups(root);
			await CheckRecovery(root);
			Assert(PwNavigationPolicy.IsLogoutUrl("https://pwonline.ru/?do=logout"), "logout query");
			Assert(PwNavigationPolicy.IsLogoutUrl("https://pwonline.ru/logout.php"), "logout path");
			Assert(!PwNavigationPolicy.IsLogoutUrl("https://pwonline.ru/?next=logout"), "unrelated query");
			Console.WriteLine("Session checks passed.");
		}
		finally
		{
			Directory.Delete(root, true);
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
		backups.MarkSignedOut();
		browser = new FakeBrowser();
		Assert(!await new AccountManager(browser).VerifyOrRestoreAsync(account, backups)
			&& browser.Writes.Count == 0, "no automatic sign-in after logout");
	}

	private sealed class FakeBrowser : IBrowser
	{
		private string _siteId = "";
		public bool FailOnce;
		public readonly List<string> Writes = new();
		public Uri Source => new("https://pwonline.ru/");
		public bool CurrentProfileWasCreated => false;
		public Task<string> ExecuteScriptAsync(string script) => Task.FromResult(_siteId);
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
			if (FailOnce)
			{
				FailOnce = false;
				throw new IOException();
			}
			_siteId = Writes.Last() is "guest" or "original" ? "" : Writes.Last();
			return Task.CompletedTask;
		}
		public Task NavigateAsync(string url) => throw new NotSupportedException();
		public Task ReloadAsync() => throw new NotSupportedException();
		public Task ImportCookiesAsync(Cookie[] cookies) => throw new NotSupportedException();
		public Task CreateNewSessionAsync(BrowserSessionIsolationMode? overrideMode, string? persistentProfileId)
			=> throw new NotSupportedException();
		public Task ApplyAntiDetectAsync(FingerprintProfile profile) => throw new NotSupportedException();
	}
}
