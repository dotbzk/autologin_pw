using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Pw.Hub.Infrastructure.Logging;

namespace Pw.Hub.Services;

public static class AuthState
{
	private class AuthPersisted
	{
		public string Token { get; set; }
	}

	private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pw.Hub");

	private static readonly string FilePath = Path.Combine(Folder, "auth.json");

	public static string Token { get; private set; }

	public static UserDto CurrentUser { get; private set; }

	public static bool IsSignedIn => !string.IsNullOrWhiteSpace(Token)
		&& !string.IsNullOrWhiteSpace(CurrentUser?.UserId);

	private static readonly string SelectedAccountPath = Path.Combine(Folder, "selected.txt");

	public static string? ReadLastAccount()
	{
		try
		{
			if (File.Exists(SelectedAccountPath))
			{
				return File.ReadAllText(SelectedAccountPath).Trim();
			}
			// Earlier versions stored one selection per module login. Only migrate
			// an unambiguous selection and let MainWindow verify it against the local DB.
			if (Directory.Exists(Folder))
			{
				string[] previous = Directory.GetFiles(Folder, "selected-*.txt");
				if (previous.Length == 1)
				{
					return File.ReadAllText(previous[0]).Trim();
				}
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			Log.For<MainWindow>().Warn("Не удалось прочитать выбранный аккаунт.");
		}
		return null;
	}

	public static void RememberAccount(string accountId)
	{
		try
		{
			Directory.CreateDirectory(Folder);
			File.WriteAllText(SelectedAccountPath, accountId);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			Log.For<MainWindow>().Warn("Не удалось запомнить выбранный аккаунт.");
		}
	}

	private static void Load()
	{
		try
		{
			if (File.Exists(FilePath))
			{
				Token = JsonSerializer.Deserialize<AuthPersisted>(File.ReadAllText(FilePath))?.Token;
				CurrentUser = null;
			}
		}
		catch
		{
		}
	}

	public static void Save()
	{
		try
		{
			Directory.CreateDirectory(Folder);
			string contents = JsonSerializer.Serialize(new AuthPersisted
			{
				Token = Token
			}, new JsonSerializerOptions
			{
				WriteIndented = true
			});
			File.WriteAllText(FilePath, contents);
		}
		catch
		{
		}
	}

	public static async Task<bool> VerifyModuleSessionAsync()
	{
		if (string.IsNullOrWhiteSpace(Token))
		{
			Load();
		}
		if (string.IsNullOrWhiteSpace(Token))
		{
			return false;
		}
		var api = new ModulesApiClient();
		UserDto user = await api.MeAsync();
		if (api.Token != Token)
		{
			return false;
		}
		CurrentUser = user;
		return IsSignedIn;
	}

	public static void Set(string token, UserDto user, bool remember)
	{
		if (!remember && File.Exists(FilePath))
		{
			// A later startup must not silently sign in as the previous remembered user.
			File.Delete(FilePath);
		}
		Token = token;
		CurrentUser = user;
		if (remember)
		{
			Save();
		}
	}
}
