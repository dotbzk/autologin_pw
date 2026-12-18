using System;
using System.IO;
using System.Text.Json;
using Pw.Hub.Infrastructure.Logging;

namespace Pw.Hub.Services;

internal static class ProfileHealth
{
	internal static void Check(string folder)
	{
		// WebView2 normally nests Chromium data under EBWebView. Older layouts can use the root.
		string nested = Path.Combine(folder, "EBWebView");
		string root = Directory.Exists(nested) ? nested : folder;
		foreach (string name in new[] { "Local State", "Default/Preferences", "Default/Network/Cookies", "Default/Cookies" })
		{
			string path = Path.Combine(root, name);
			if (!File.Exists(path))
				continue;
			try
			{
				using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				if (name.EndsWith("/Cookies", StringComparison.Ordinal))
				{
					byte[] header = new byte[16];
					stream.ReadExactly(header);
					if (!header.AsSpan().SequenceEqual("SQLite format 3\0"u8))
						throw new InvalidDataException();
				}
				else
				{
					using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 256 });
					if (json.RootElement.ValueKind != JsonValueKind.Object)
						throw new InvalidDataException();
				}
			}
			catch (Exception ex) when (ex is InvalidDataException or JsonException or EndOfStreamException)
			{
				Log.For<WebCoreBrowser>().Warn("Признаки повреждения профиля WebView2: " + name);
				throw new InvalidDataException("Профиль WebView2 может быть повреждён. Файлы сохранены. Подробности в журнале.");
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Log.For<WebCoreBrowser>().Warn("Файл профиля недоступен для проверки: " + name + " (" + ex.GetType().Name + ")");
			}
		}
	}
}
