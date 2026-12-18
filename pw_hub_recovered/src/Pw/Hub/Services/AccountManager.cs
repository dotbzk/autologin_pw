using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Pw.Hub.Abstractions;
using Pw.Hub.Infrastructure;
using Pw.Hub.Infrastructure.Logging;
using Pw.Hub.Models;

namespace Pw.Hub.Services;

public class AccountManager(IBrowser browser) : IAccountManager
{
	private static readonly ILogger _log = Log.For<AccountManager>();

	private const string Home = "https://pwonline.ru/";
	private static readonly string CookieFolder = Path.Combine(AppContext.BaseDirectory, "Cookies");
	private readonly Dictionary<string, DateTime> _retryAfter = new();
	private bool _observedLogout;

	private volatile bool _isChanging;

	private readonly SemaphoreSlim _semaphoreSlim = new SemaphoreSlim(1, 1);

	private PropertyChangedEventHandler _accountPropertyChangedHandler;

	private const string FingerprintFolder = "Fingerprints";

	private const string FingerprintFileExtension = ".fp.json";

	public Account CurrentAccount { get; private set; }

	public bool IsChanging => _isChanging;

	public Func<Task>? EnsureNewSessionBeforeSwitchAsync { get; set; }

	public event Action<Account> CurrentAccountChanged;

	public event Action<Account> CurrentAccountDataChanged;

	public event Action<bool> CurrentAccountChanging;

	public Task ChangeAccountAsync(string accountId, AccountSwitchOptions opts) =>
		SwitchAsync(accountId, opts);

	private void SetChanging(bool value)
	{
		_isChanging = value;
		try
		{
			this.CurrentAccountChanging?.Invoke(value);
		}
		catch
		{
		}
	}

	public async Task<Account[]> GetAccountsAsync()
	{
		Account[] result;
		await using (AppDbContext appDbContext = new AppDbContext())
		{
			result = appDbContext.Accounts.Include((Account x) => x.Squad).Include((Account x) => x.Servers).ThenInclude((AccountServer x) => x.Characters)
				.ToArray();
		}
		return result;
	}

	public Task ChangeAccountAsync(string accountId) => SwitchAsync(accountId, null);

	private async Task SwitchAsync(string accountId, AccountSwitchOptions? options)
	{
		await _semaphoreSlim.WaitAsync();
		SetChanging(true);
		try
		{
			try
			{
				await SaveCookies();
			}
			catch (Exception ex)
			{
				_log.Warn("Не удалось проверить предыдущую сессию перед переключением: " + ex.GetType().Name);
			}
			await using AppDbContext db = new AppDbContext();
			Account account = await db.Accounts.FindAsync(accountId)
				?? throw new InvalidOperationException("Аккаунт не найден");
			string previousUri = browser.Source?.ToString();
			if (!PwNavigationPolicy.IsAllowedUrl(previousUri) || PwNavigationPolicy.IsLogoutUrl(previousUri))
				previousUri = Home;

			if (options is { CreateFreshSession: true } fresh)
				await browser.CreateNewSessionAsync(fresh.SessionMode);
			else if (options.HasValue && EnsureNewSessionBeforeSwitchAsync != null)
				await EnsureNewSessionBeforeSwitchAsync();
			else
				await browser.CreateNewSessionAsync(BrowserSessionIsolationMode.SeparateProfile, account.Id);

			if (CurrentAccount != null && _accountPropertyChangedHandler != null)
				CurrentAccount.PropertyChanged -= _accountPropertyChangedHandler;
			CurrentAccount = account;
			_observedLogout = false;
			AttachToCurrentAccountPropertyChanged();
			FingerprintProfile profile = await LoadOrCreateFingerprintAsync(account.Id);
			await browser.ApplyAntiDetectAsync(profile);
			if (options is not { CreateFreshSession: true } && browser.CurrentProfileWasCreated && !string.IsNullOrEmpty(account.SiteId))
				_log.Info("Профиль ранее привязанного аккаунта создан заново.");

			await LoadPageAsync(Home);
			if (!await VerifyOrRestoreAsync(account, new SessionBackups(account, CookieFolder)))
				return;
			await SaveCookies();
			account.LastVisit = DateTime.UtcNow;
			await db.SaveChangesAsync();
			if (previousUri != Home)
				await browser.NavigateAndWaitAsync(previousUri);
			CurrentAccountChanged?.Invoke(account);
		}
		catch (Exception ex)
		{
			_log.Warn("Переключение аккаунта прервано: " + ex.GetType().Name);
			throw;
		}
		finally
		{
			SetChanging(false);
			_semaphoreSlim.Release();
		}
	}

	private async Task LoadPageAsync(string url)
	{
		await browser.NavigateAndWaitAsync(url);
		if (!await browser.WaitForElementExistsAsync(".main_menu", 10000))
		{
			_log.Warn("На странице PW Online не появилось меню. Проверка авторизации прервана.");
			throw new TimeoutException("PW Online не загрузил меню. Авторизация не проверена.");
		}
	}

	public Task<bool> IsAuthorizedAsync() => IsAuthorizedAsync(CurrentAccount);

	private async Task<bool> IsAuthorizedAsync(Account account)
	{
		if (!(await browser.WaitForElementExistsAsync(".auth_h > h2 > a > strong", 1500)))
		{
			return false;
		}
		string text = await GetSiteId();
		if (string.IsNullOrWhiteSpace(text))
		{
			await Task.Delay(200);
			text = await GetSiteId();
		}
		return !string.IsNullOrWhiteSpace(text) && text == account?.SiteId;
	}

	public async Task ImportBrowserSessionAsync(Cookie[] cookies)
	{
		await _semaphoreSlim.WaitAsync();
		SetChanging(value: true);
		try
		{
			if (CurrentAccount == null)
			{
				throw new InvalidOperationException("Перед импортом браузерной сессии выберите аккаунт в PW Hub.");
			}
			Cookie[] allowedCookies = (cookies ?? Array.Empty<Cookie>())
				.Where((Cookie cookie) => PwNavigationPolicy.IsCookieDomain(cookie.Domain))
				.ToArray();
			if (allowedCookies.Length == 0)
			{
				throw new InvalidOperationException("Браузер не передал cookies авторизации PW.");
			}
			Cookie[] previousCookies = await GetPwCookiesAsync();
			try
			{
				await browser.ImportCookiesAsync(allowedCookies);
				await LoadPageAsync(Home);
				if (!(await browser.WaitForElementExistsAsync(".auth_h > h2 > a > strong", 10000)))
				{
					throw new InvalidOperationException("Импортированная браузерная сессия не авторизована на PW Online.");
				}
				string siteId = await GetSiteId();
				if (string.IsNullOrWhiteSpace(siteId))
				{
					throw new InvalidOperationException("Импортированная браузерная сессия не авторизована на PW Online.");
				}
				if (!string.IsNullOrWhiteSpace(CurrentAccount.SiteId)
					&& !string.Equals(CurrentAccount.SiteId, siteId, StringComparison.Ordinal))
				{
					throw new InvalidOperationException("Импортированная сессия принадлежит другому аккаунту PW Online.");
				}
				await using AppDbContext db = new AppDbContext();
				Account account = await db.Accounts.FindAsync(CurrentAccount.Id)
					?? throw new InvalidOperationException("Выбранный аккаунт больше не существует.");
				if (string.IsNullOrWhiteSpace(account.SiteId))
				{
					account.SiteId = siteId;
					CurrentAccount.SiteId = siteId;
				}
				account.LastVisit = DateTime.UtcNow;
				CurrentAccount.LastVisit = account.LastVisit;
				await db.SaveChangesAsync();
				await SaveCookies(newLogin: true);
				CurrentAccountChanged?.Invoke(CurrentAccount);
			}
			catch
			{
				try
				{
					await browser.ReplacePwCookiesAsync(previousCookies);
					await browser.ReloadAsync();
				}
				catch
				{
				}
				throw;
			}
		}
		finally
		{
			SetChanging(value: false);
			_semaphoreSlim.Release();
		}
	}

	public async Task<Cookie[]> ExportBrowserSessionAsync(string accountId)
	{
		await _semaphoreSlim.WaitAsync();
		try
		{
			if (CurrentAccount == null)
			{
				throw new InvalidOperationException("Перед экспортом браузерной сессии выберите аккаунт в PW Hub.");
			}
			if (!string.Equals(CurrentAccount.Id, accountId, StringComparison.Ordinal))
			{
				throw new InvalidOperationException("Выбранный аккаунт PW Hub изменился. Обновите расширение и повторите попытку.");
			}
			if (!await IsAuthorizedAsync())
				throw new InvalidOperationException("Аккаунт PW Online не подтверждён.");
			Cookie[] cookies = await GetPwCookiesAsync();
			if (cookies.Length == 0)
			{
				throw new InvalidOperationException("В выбранном аккаунте PW Hub не найдены cookies авторизации PW.");
			}
			return cookies;
		}
		finally
		{
			_semaphoreSlim.Release();
		}
	}

	public async Task SaveCurrentSessionAsync()
	{
		await _semaphoreSlim.WaitAsync();
		try
		{
			await SaveCookies();
		}
		finally
		{
			_semaphoreSlim.Release();
		}
	}

	public Task<Account> GetAccountAsync() => Task.FromResult(CurrentAccount);

	public async Task<string> GetSiteId()
	{
		string value = await browser.ExecuteScriptAsync("document.querySelector('.auth_h > h2 > a > strong')?.innerText.trim() ?? ''");
		if (value == null || value == "null")
			throw new InvalidOperationException("Не удалось прочитать данные аккаунта на странице PW Online.");
		return value;
	}

	private void AttachToCurrentAccountPropertyChanged()
	{
		INotifyPropertyChanged currentAccount = CurrentAccount;
		if (currentAccount == null)
		{
			return;
		}
		if (_accountPropertyChangedHandler == null)
		{
			_accountPropertyChangedHandler = delegate
			{
				try
				{
					this.CurrentAccountDataChanged?.Invoke(CurrentAccount);
				}
				catch
				{
				}
			};
		}
		try
		{
			currentAccount.PropertyChanged += _accountPropertyChangedHandler;
		}
		catch
		{
		}
	}

	private string GetFingerprintFilePath(string accountId)
	{
		string text = (string.IsNullOrWhiteSpace(accountId) ? "unknown" : accountId.Replace(":", "_").Replace("/", "_"));
		string result = Path.Combine("Fingerprints", text + ".fp.json");
		if (!Directory.Exists("Fingerprints"))
		{
			Directory.CreateDirectory("Fingerprints");
		}
		return result;
	}

	private async Task<FingerprintProfile> LoadOrCreateFingerprintAsync(string accountId)
	{
		_ = 1;
		try
		{
			string fingerprintFilePath = GetFingerprintFilePath(accountId);
			if (File.Exists(fingerprintFilePath))
			{
				try
				{
					FingerprintProfile fingerprintProfile = JsonSerializer.Deserialize<FingerprintProfile>(await File.ReadAllTextAsync(fingerprintFilePath), JsonSerializerOptions.Web);
					if (fingerprintProfile != null)
					{
						return fingerprintProfile;
					}
				}
				catch
				{
				}
			}
			FingerprintProfile created = FingerprintGenerator.Generate();
			try
			{
				string contents = JsonSerializer.Serialize(created, JsonSerializerOptions.Web);
				await File.WriteAllTextAsync(GetFingerprintFilePath(accountId), contents);
			}
			catch
			{
			}
			return created;
		}
		catch
		{
			return FingerprintGenerator.Generate();
		}
	}

	public void MarkSignedOut()
	{
		if (CurrentAccount == null)
			return;
		_observedLogout = false;
		new SessionBackups(CurrentAccount, CookieFolder).MarkSignedOut();
	}

	public async Task CheckPageSessionAsync(Account account)
	{
		if (IsChanging || !ReferenceEquals(CurrentAccount, account))
			return;
		await _semaphoreSlim.WaitAsync();
		try
		{
			if (!ReferenceEquals(CurrentAccount, account) || !PwNavigationPolicy.IsAllowedUrl(browser.Source?.AbsoluteUri))
				return;
			string siteId = await GetSiteId();
			if (!string.IsNullOrWhiteSpace(siteId) && siteId == account.SiteId)
			{
				await SaveCookies(newLogin: _observedLogout);
				return;
			}
			var backups = new SessionBackups(account, CookieFolder);
			if (backups.IsSignedOut && string.IsNullOrWhiteSpace(siteId))
			{
				_observedLogout = true;
				return;
			}
			if (PwNavigationPolicy.IsLogoutUrl(browser.Source?.AbsoluteUri)
				|| !await browser.ElementExistsAsync(".main_menu")
				|| await browser.ExecuteScriptAsync("Array.from(document.querySelectorAll('input[type=password],iframe[src*=captcha]')).some(e => e.getClientRects().length > 0)") == "true")
				return;
			SetChanging(true);
			if (await VerifyOrRestoreAsync(account, backups))
				await SaveCookies(newLogin: _observedLogout);
		}
		finally
		{
			if (IsChanging)
				SetChanging(false);
			_semaphoreSlim.Release();
		}
	}

	internal async Task<bool> VerifyOrRestoreAsync(Account account, SessionBackups backups)
	{
		Uri initialPage = browser.Source;
		if (await IsAuthorizedAsync(account))
			return true;
		if (!string.IsNullOrWhiteSpace(await GetSiteId()))
		{
			_log.Warn("На странице обнаружен другой аккаунт. Восстановление пропущено.");
			return false;
		}
		if (backups.IsSignedOut)
		{
			_observedLogout = true;
			_log.Info("Восстановление пропущено после ручного выхода.");
			return false;
		}
		if (string.IsNullOrWhiteSpace(account.SiteId))
		{
			_log.Info("Аккаунт ещё не привязан к PW Online. Требуется вход на сайте.");
			return false;
		}
		if (_retryAfter.TryGetValue(account.Id, out DateTime retry) && retry > DateTime.UtcNow)
			return false;

		Cookie[] original = await GetPwCookiesAsync();
		_log.Warn(original.Length == 0
			? "Авторизация отсутствует. В профиле нет cookies PW Online."
			: "Cookies присутствуют, но сайт не подтвердил авторизацию.");
		var candidates = await Task.Run(backups.Candidates);
		if (candidates.Count == 0)
		{
			_log.Warn("Сайт загрузился без авторизации. Доступных копий сессии нет.");
			return false;
		}
		if (initialPage != browser.Source || !await browser.ElementExistsAsync(".main_menu"))
			return false;
		_retryAfter[account.Id] = DateTime.UtcNow.AddMinutes(2);
		bool accepted = false;
		bool changed = false;
		try
		{
			for (int index = 0; index < candidates.Count; index++)
			{
				if (backups.IsSignedOut || !string.IsNullOrWhiteSpace(await GetSiteId()))
					break;
				_log.Info($"Проверка копии сессии {index + 1} из {candidates.Count}.");
				changed = true;
				try
				{
					await browser.ReplacePwCookiesAsync(candidates[index]);
				}
				catch (ArgumentException)
				{
					_log.Warn("Некорректный формат cookies. Копия пропущена.");
					continue;
				}
				await LoadPageAsync(Home);
				if (backups.IsSignedOut)
					break;
				if (await IsAuthorizedAsync(account))
				{
					accepted = true;
					_log.Info("Сессия восстановлена. Аккаунт подтверждён.");
					return true;
				}
				if (!string.IsNullOrWhiteSpace(await GetSiteId()))
				{
					_log.Warn("Копия принадлежит другому аккаунту. Восстановление отменено.");
					break;
				}
				_log.Warn("Сайт не подтвердил вход по этой копии.");
			}
			return false;
		}
		finally
		{
			if (changed && !accepted && !backups.IsSignedOut)
			{
				try
				{
					await browser.ReplacePwCookiesAsync(original);
					_log.Info("Возвращены исходные cookies профиля. История сохранена.");
				}
				catch (Exception ex)
				{
					_log.Warn("Не удалось вернуть исходные cookies профиля: " + ex.GetType().Name);
					throw;
				}
				await browser.NavigateAndWaitAsync(Home);
			}
		}
	}

	private async Task<Cookie[]> GetPwCookiesAsync() =>
		(await browser.GetCookiesAsync()).Where(c => PwNavigationPolicy.IsCookieDomain(c.Domain)).ToArray();

	private async Task SaveCookies(bool newLogin = false)
	{
		Account account = CurrentAccount;
		if (string.IsNullOrWhiteSpace(account?.SiteId) || await GetSiteId() != account.SiteId)
			return;
		Cookie[] cookies = await GetPwCookiesAsync();
		if (cookies.Length == 0 || await GetSiteId() != account.SiteId)
			return;
		var backups = new SessionBackups(account, CookieFolder);
		await Task.Run(() => backups.Save(cookies, newLogin));
		_retryAfter.Remove(account.Id);
		if (!backups.IsSignedOut)
			_observedLogout = false;
	}
}
