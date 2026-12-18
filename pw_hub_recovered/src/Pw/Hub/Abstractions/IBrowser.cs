using System;
using System.Threading.Tasks;
using Pw.Hub.Models;

namespace Pw.Hub.Abstractions;

public interface IBrowser
{
	Uri Source { get; }

	bool CurrentProfileWasCreated { get; }

	Task<string> ExecuteScriptAsync(string script);

	Task NavigateAsync(string url);

	Task NavigateAndWaitAsync(string url);

	Task ReloadAsync();

	Task<bool> ElementExistsAsync(string selector);

	Task<bool> WaitForElementExistsAsync(string selector, int timeoutMs = 5000);

	Task<Cookie[]> GetCookiesAsync();

	Task ReplacePwCookiesAsync(Cookie[] cookies);

	Task ImportCookiesAsync(Cookie[] cookies);

	Task CreateNewSessionAsync(BrowserSessionIsolationMode? overrideMode = null, string? persistentProfileId = null);

	Task ApplyAntiDetectAsync(FingerprintProfile profile);
}
