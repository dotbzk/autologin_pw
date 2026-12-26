using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Pw.Hub.Infrastructure.Logging;
using Pw.Hub.Models;

namespace Pw.Hub.Services;

internal static class SessionDiagnostics
{
	// Only the local profile key is hashed. Never include a site login, cookie or URL.
	internal static IDisposable Begin(string? accountId, string operation) =>
		Log.BeginScope(new Dictionary<string, object?>
		{
			["profile"] = string.IsNullOrEmpty(accountId) ? null :
				Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(accountId)).AsSpan(0, 6)),
			["checkId"] = Guid.NewGuid().ToString("N")[..12],
			["operation"] = operation
		});

	internal static Dictionary<string, object?> Cookies(Cookie[] cookies)
	{
		int session = cookies.Count(c => c.IsSession);
		DateTime now = DateTime.UtcNow;
		return new()
		{
			["cookieCount"] = cookies.Length,
			["sessionCookies"] = session,
			["persistentCookies"] = cookies.Length - session,
			["expiredCookies"] = cookies.Count(c => !c.IsSession && c.Expires.ToUniversalTime() <= now)
		};
	}

	internal static Dictionary<string, object?> Failure(Exception error) => new()
	{
		["errorType"] = error.GetType().Name,
		["hresult"] = $"0x{error.HResult:X8}",
		["httpStatus"] = (error as SiteRefusalException)?.Status
	};
}
