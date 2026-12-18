using System;

namespace Pw.Hub.Services;

public static class PwNavigationPolicy
{
	public static bool IsAllowedUrl(string? value)
	{
		if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
			|| (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
		{
			return false;
		}
		return IsCookieDomain(uri.IdnHost);
	}

	public static bool IsCookieDomain(string? domain)
	{
		string host = (domain ?? "").Trim().TrimStart('.').ToLowerInvariant();
		return host == "pwonline.ru" || host.EndsWith(".pwonline.ru", StringComparison.Ordinal)
			|| host == "pw.mail.ru" || host.EndsWith(".pw.mail.ru", StringComparison.Ordinal);
	}

	public static bool IsLogoutUrl(string? value)
	{
		if (!IsAllowedUrl(value))
			return false;
		Uri uri = new Uri(value);
		string action = System.IO.Path.GetFileNameWithoutExtension(uri.AbsolutePath.TrimEnd('/'));
		if (IsLogout(action))
			return true;
		var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
		return IsLogout(query["do"]) || IsLogout(query["action"]) || IsLogout(query["act"]);

		static bool IsLogout(string? name) => name?.ToLowerInvariant() is "logout" or "signout" or "logoff" or "exit";
	}

	public static string? BuildAllowedUrl(string? input)
	{
		if (string.IsNullOrWhiteSpace(input))
		{
			return null;
		}
		string value = input.Trim();
		if (value.StartsWith("/", StringComparison.Ordinal))
		{
			value = "https://pwonline.ru" + value;
		}
		else if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
			&& !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
		{
			value = "https://" + value;
		}
		return IsAllowedUrl(value) ? value : null;
	}
}
