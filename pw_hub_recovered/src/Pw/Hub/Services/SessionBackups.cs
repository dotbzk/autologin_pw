using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pw.Hub.Infrastructure.Logging;
using Pw.Hub.Models;

namespace Pw.Hub.Services;

internal sealed class SessionBackups
{
	private const int Limit = 3;
	private static readonly ILogger Log = Infrastructure.Logging.Log.For<SessionBackups>();
	private static readonly object Gate = new();
	private static readonly HashSet<string> SignedOut = new();
	private readonly string _folder;
	private readonly string _legacy;
	private readonly string _marker;
	private readonly byte[] _entropy;

	internal SessionBackups(Account account, string root)
	{
		string id = account.Id;
		if (string.IsNullOrWhiteSpace(id) || id != Path.GetFileName(id) || id is "." or "..")
			throw new InvalidDataException("Некорректный идентификатор аккаунта.");
		_folder = Path.Combine(root, "History", id);
		_marker = Path.Combine(_folder, "signed-out");
		_legacy = Path.Combine(root, id + ".json");
		_entropy = SHA256.HashData(Encoding.UTF8.GetBytes(id + "\0" + account.SiteId));
	}

	internal bool IsSignedOut
	{
		get
		{
			lock (Gate)
				return SignedOut.Contains(_folder) || File.Exists(_marker);
		}
	}

	internal void MarkSignedOut()
	{
		lock (Gate)
		{
			SignedOut.Add(_folder);
			try
			{
				Directory.CreateDirectory(_folder);
				File.WriteAllText(_marker, string.Empty);
				Log.Info("Явный выход из PW Online. Автовосстановление отключено до нового входа.");
			}
			catch (Exception ex) when (IsStorageError(ex))
			{
				Log.Warn("Не удалось записать признак выхода из PW Online на диск.");
			}
		}
	}

	private IEnumerable<string> History()
	{
		return Directory.Exists(_folder)
			? Directory.GetFiles(_folder, "*.dpapi").OrderByDescending(path => path, StringComparer.Ordinal)
			: Array.Empty<string>();
	}

	private static bool IsStorageError(Exception ex) =>
		ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException;

	private Cookie[] Read(string path)
	{
		try
		{
			byte[] bytes = File.ReadAllBytes(path);
			if (path != _legacy)
				bytes = ProtectedData.Unprotect(bytes, _entropy, DataProtectionScope.CurrentUser);
			Cookie[] cookies = JsonSerializer.Deserialize<Cookie[]>(bytes, JsonSerializerOptions.Web);
			if (cookies == null || cookies.Length == 0 || cookies.Any(c => c == null
				|| string.IsNullOrWhiteSpace(c.Name) || c.Value == null || string.IsNullOrEmpty(c.Path)))
				throw new JsonException();
			return cookies.Where(c => PwNavigationPolicy.IsCookieDomain(c.Domain)).ToArray();
		}
		catch (Exception ex) when (IsStorageError(ex))
		{
			Log.Warn("Копия сессии повреждена или недоступна: " + ex.GetType().Name, SessionDiagnostics.Failure(ex));
			return Array.Empty<Cookie>();
		}
	}

	internal List<Cookie[]> Candidates()
	{
		lock (Gate)
		{
			var result = new List<Cookie[]>();
			if (IsSignedOut)
				return result;
			try
			{
				var paths = History().Take(Limit).ToList();
				if (paths.Count < Limit && File.Exists(_legacy))
					paths.Add(_legacy);
				foreach (string path in paths)
				{
					Cookie[] saved = Read(path);
					var cookies = saved.Where(c => c.IsSession || c.Expires.ToUniversalTime() > DateTime.UtcNow).ToArray();
					var details = SessionDiagnostics.Cookies(saved);
					details["legacy"] = path == _legacy;
					details["usableCookies"] = cookies.Length;
					Log.Info($"Копия сессии проверена. Пригодно cookies: {cookies.Length} из {saved.Length}.", details);
					if (cookies.Length > 0)
						result.Add(cookies);
					else
						Log.Warn("В копии нет пригодных cookies PW Online.");
				}
			}
			catch (Exception ex) when (IsStorageError(ex))
			{
				Log.Warn("История сессий недоступна: " + ex.GetType().Name);
			}
			return result;
		}
	}

	internal void Save(Cookie[] cookies, bool newLogin)
	{
		lock (Gate)
		{
			if (cookies.Length == 0)
				return;
			if (IsSignedOut && !newLogin)
			{
				Log.Info("Запись копии пропущена из-за отметки о ручном выходе.");
				return;
			}
			try
			{
				Directory.CreateDirectory(_folder);
				string[] history = History().Take(Limit).ToArray();
				byte[] bytes = Serialize(cookies);
				string duplicate = history.FirstOrDefault(path => bytes.AsSpan().SequenceEqual(Serialize(Read(path))));
				if (duplicate == null || duplicate != history[0])
				{
					byte[] encrypted = ProtectedData.Protect(bytes, _entropy, DataProtectionScope.CurrentUser);
					long stamp = DateTime.UtcNow.Ticks;
					if (history.Length > 0 && long.TryParse(Path.GetFileName(history[0]).Split('-')[0], out long last))
						stamp = Math.Max(stamp, last + 1);
					string target = Path.Combine(_folder, $"{stamp:D19}-{Guid.NewGuid():N}.dpapi");
					string temp = target + ".tmp";
					try
					{
						File.WriteAllBytes(temp, encrypted);
						File.Move(temp, target);
						Log.Info("Записана зашифрованная копия сессии.", SessionDiagnostics.Cookies(cookies));
						if (duplicate != null)
							File.Delete(duplicate);
					}
					finally
					{
						File.Delete(temp);
					}
				}
				if (newLogin && IsSignedOut)
				{
					File.Delete(_marker);
					SignedOut.Remove(_folder);
					Log.Info("Новый вход подтверждён. Автовосстановление снова включено.");
				}
				foreach (string old in History().Skip(Limit))
					File.Delete(old);
			}
			catch (Exception ex) when (IsStorageError(ex))
			{
				Log.Warn("Не удалось обновить историю сессий: " + ex.GetType().Name, SessionDiagnostics.Failure(ex));
			}
		}
	}

	private static byte[] Serialize(IEnumerable<Cookie> cookies) =>
		JsonSerializer.SerializeToUtf8Bytes(cookies.OrderBy(c => c.Domain, StringComparer.Ordinal)
			.ThenBy(c => c.Path, StringComparer.Ordinal).ThenBy(c => c.Name, StringComparer.Ordinal),
			JsonSerializerOptions.Web);
}
