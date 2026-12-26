using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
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

	public Account CurrentAccount { get; private set; }

	public bool IsChanging => _isChanging;

	public event Action<Account> CurrentAccountChanged;

	public event Action<Account> CurrentAccountDataChanged;

	public event Action<bool> CurrentAccountChanging;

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

	public Task ChangeAccountAsync(string accountId) => SwitchAsync(accountId, restorePreviousPage: true);

	public Task<bool> SwitchForScriptAsync(string accountId) =>
		SwitchAsync(accountId, restorePreviousPage: false);

	private async Task<bool> SwitchAsync(string accountId, bool restorePreviousPage)
	{
		await _semaphoreSlim.WaitAsync();
		SetChanging(true);
		using var trace = SessionDiagnostics.Begin(accountId, restorePreviousPage ? "переключение" : "скрипт");
		var timer = Stopwatch.StartNew();
		string stage = "поиск аккаунта";
		try
		{
			if (CurrentAccount != null)
			{
				using var previous = SessionDiagnostics.Begin(CurrentAccount.Id, "перед переключением");
				try
				{
					await SaveCookies();
				}
				catch (Exception ex)
				{
					_log.Warn("Не удалось проверить предыдущую сессию перед переключением.", SessionDiagnostics.Failure(ex));
				}
			}
			_log.Info("Начата проверка сессии PW Online.");
			await using AppDbContext db = new AppDbContext();
			Account account = await db.Accounts.FindAsync(accountId)
				?? throw new InvalidOperationException("Аккаунт не найден");
			string previousUri = browser.Source?.ToString();
			if (!PwNavigationPolicy.IsAllowedUrl(previousUri) || PwNavigationPolicy.IsLogoutUrl(previousUri))
				previousUri = Home;

			stage = "открытие профиля и проверка входа";
			if (!await OpenProfileAsync(account, new SessionBackups(account, CookieFolder)))
			{
				_log.Warn("Вход в выбранный аккаунт не подтверждён.");
				return false;
			}
			stage = "сохранение сессии";
			await SaveCookies();
			account.LastVisit = DateTime.UtcNow;
			await db.SaveChangesAsync();
			stage = "возврат на предыдущую страницу";
			if (restorePreviousPage && previousUri != Home)
				await browser.NavigateAndWaitAsync(previousUri);
			stage = "обновление интерфейса";
			CurrentAccountChanged?.Invoke(account);
			_log.Info($"Проверка сессии завершена успешно за {timer.ElapsedMilliseconds} мс.");
			return true;
		}
		catch (Exception ex)
		{
			_log.Warn($"Переключение прервано на этапе «{stage}» через {timer.ElapsedMilliseconds} мс. Ошибка {ex.GetType().Name}.",
				SessionDiagnostics.Failure(ex));
			throw;
		}
		finally
		{
			SetChanging(false);
			_semaphoreSlim.Release();
		}
	}

	internal async Task<bool> OpenProfileAsync(Account account, SessionBackups backups)
	{
		await browser.CreateNewSessionAsync(BrowserSessionIsolationMode.SeparateProfile, account.Id);
		if (CurrentAccount != null && _accountPropertyChangedHandler != null)
			CurrentAccount.PropertyChanged -= _accountPropertyChangedHandler;
		CurrentAccount = account;
		_observedLogout = false;
		AttachToCurrentAccountPropertyChanged();
		_log.Info(browser.CurrentProfileWasCreated ? "Создан новый профиль WebView2." : "Открыт существующий профиль WebView2.",
			new Dictionary<string, object?>
			{
				["profileCreated"] = browser.CurrentProfileWasCreated,
				["accountLinked"] = !string.IsNullOrWhiteSpace(account.SiteId),
				["signedOut"] = backups.IsSignedOut,
				["lastVisit"] = account.LastVisit == DateTime.MinValue ? null : account.LastVisit
			});

		try
		{
			await LoadPageAsync(Home);
		}
		catch (SiteRefusalException ex) when (ex.Status == 403 && !string.IsNullOrWhiteSpace(account.SiteId))
		{
			// Only the freshly opened profile can finish signing in here. Never retry
			// the request or replace its cookies on an HTTP error.
			if (await WaitForProfileSignInAsync(account, backups))
				return true;
			throw;
		}
		return await VerifyOrRestoreAsync(account, backups);
	}

	private async Task<bool> WaitForProfileSignInAsync(Account account, SessionBackups backups)
	{
		const int timeoutMs = 8000;
		const int intervalMs = 250;
		const string readAccount = """
			document.readyState === 'complete' && document.querySelector('.main_menu')
				? (document.querySelector('.auth_h > h2 > a > strong')?.innerText.trim() ?? '')
				: ''
			""";
		var timer = Stopwatch.StartNew();
		_log.Info("Получен HTTP 403. Ожидаю завершения загрузки профиля до 8 секунд без повторного запроса.");
		while (timer.ElapsedMilliseconds < timeoutMs)
		{
			Uri page = browser.Source;
			if (!ReferenceEquals(account, CurrentAccount) || backups.IsSignedOut
				|| !PwNavigationPolicy.IsAllowedUrl(page?.AbsoluteUri) || PwNavigationPolicy.IsLogoutUrl(page.AbsoluteUri))
			{
				_log.Info("Ожидание остановлено из-за выхода, смены аккаунта или перехода за пределы PW Online.");
				return false;
			}
			string siteId;
			try
			{
				siteId = await browser.ExecuteScriptAsync(readAccount)
					.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(1, timeoutMs - timer.ElapsedMilliseconds)));
			}
			catch (TimeoutException)
			{
				break;
			}
			catch (Exception error)
			{
				_log.Warn("Не удалось проверить страницу после HTTP 403.", SessionDiagnostics.Failure(error));
				return false;
			}
			if (page == browser.Source && !string.IsNullOrWhiteSpace(siteId) && siteId != "null")
			{
				if (siteId != account.SiteId || !ReferenceEquals(account, CurrentAccount) || backups.IsSignedOut)
				{
					_log.Warn("После HTTP 403 аккаунт не совпал с выбранным профилем или выполнен выход.");
					return false;
				}
				_log.Info($"После HTTP 403 вход в выбранный аккаунт подтверждён через {timer.ElapsedMilliseconds} мс.");
				return true;
			}
			await Task.Delay((int)Math.Clamp(timeoutMs - timer.ElapsedMilliseconds, 0, intervalMs));
		}
		_log.Warn("За 8 секунд после HTTP 403 вход не подтверждён. Переключение прервано.");
		return false;
	}

	private async Task LoadPageAsync(string url)
	{
		try
		{
			await browser.NavigateAndWaitAsync(url);
		}
		catch (Exception ex)
		{
			_log.Warn("Ошибка загрузки главной страницы PW Online. Вход пока не подтверждён.", SessionDiagnostics.Failure(ex));
			throw;
		}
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
			_log.Info("За 1,5 с на странице не появился элемент с именем аккаунта.");
			return false;
		}
		string text = await GetSiteId();
		if (string.IsNullOrWhiteSpace(text))
		{
			await Task.Delay(200);
			text = await GetSiteId();
		}
		if (string.IsNullOrWhiteSpace(text))
			_log.Warn("Элемент аккаунта найден, но имя осталось пустым после повторного чтения.");
		else if (text != account?.SiteId)
			_log.Warn("Аккаунт на странице не совпадает с привязкой профиля.");
		return !string.IsNullOrWhiteSpace(text) && text == account?.SiteId;
	}

	public async Task ImportBrowserSessionAsync(Cookie[] cookies)
	{
		await _semaphoreSlim.WaitAsync();
		SetChanging(value: true);
		using var trace = SessionDiagnostics.Begin(CurrentAccount?.Id, "импорт");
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
			_log.Info("Получены cookies PW Online для импорта.", SessionDiagnostics.Cookies(allowedCookies));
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
				_log.Info("Вход после импорта подтверждён.");
				CurrentAccountChanged?.Invoke(CurrentAccount);
			}
			catch (Exception error)
			{
				_log.Warn("Импорт сессии прерван. Возврат исходных cookies.", SessionDiagnostics.Failure(error));
				try
				{
					await browser.ReplacePwCookiesAsync(previousCookies);
					_log.Info("Восстановлены исходные cookies профиля после отмены импорта.");
					if (error is not SiteRefusalException)
						await browser.ReloadAsync();
				}
				catch (Exception rollbackError)
				{
					_log.Warn("Не удалось завершить откат импорта.", SessionDiagnostics.Failure(rollbackError));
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
			using var trace = SessionDiagnostics.Begin(CurrentAccount?.Id, "экспорт");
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
			using var trace = SessionDiagnostics.Begin(CurrentAccount?.Id, "сохранение при выходе");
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

	public void MarkSignedOut()
	{
		if (CurrentAccount == null)
			return;
		_observedLogout = false;
		using var trace = SessionDiagnostics.Begin(CurrentAccount.Id, "ручной выход");
		new SessionBackups(CurrentAccount, CookieFolder).MarkSignedOut();
	}

	public async Task CheckPageSessionAsync(Account account)
	{
		if (IsChanging || !ReferenceEquals(CurrentAccount, account))
			return;
		await _semaphoreSlim.WaitAsync();
		try
		{
			using var trace = SessionDiagnostics.Begin(account.Id, "переход");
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
				_log.Info("Подтверждён ручной выход. Копии сессии не применяются.");
				return;
			}
			if (PwNavigationPolicy.IsLogoutUrl(browser.Source?.AbsoluteUri))
			{
				_log.Info("Восстановление пропущено на странице выхода.");
				return;
			}
			if (!await browser.ElementExistsAsync(".main_menu"))
			{
				_log.Info("Меню PW Online отсутствует. Проверка после перехода пропущена.");
				return;
			}
			if (await browser.ExecuteScriptAsync("Array.from(document.querySelectorAll('input[type=password],iframe[src*=captcha]')).some(e => e.getClientRects().length > 0)") == "true")
			{
				_log.Info("Отображается форма ввода пароля или капча. Автовосстановление пропущено.");
				return;
			}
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
		{
			_log.Info("Вход подтверждён в текущем профиле без восстановления.");
			return true;
		}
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
		{
			_log.Info($"Повторное восстановление отложено до {retry:HH:mm:ss} UTC.");
			return false;
		}

		Cookie[] original = await GetPwCookiesAsync();
		_log.Warn(original.Length == 0
			? "Авторизация отсутствует. В профиле нет cookies PW Online."
			: "Cookies присутствуют, но сайт не подтвердил авторизацию.", SessionDiagnostics.Cookies(original));
		var candidates = await Task.Run(backups.Candidates);
		if (candidates.Count == 0)
		{
			_log.Warn("Сайт загрузился без авторизации. Доступных копий сессии нет.");
			return false;
		}
		if (initialPage != browser.Source || !await browser.ElementExistsAsync(".main_menu"))
		{
			_log.Info("Страница сменилась или меню исчезло. Копии не применялись.");
			return false;
		}
		_retryAfter[account.Id] = DateTime.UtcNow.AddMinutes(2);
		bool accepted = false;
		bool changed = false;
		bool refused = false;
		try
		{
			for (int index = 0; index < candidates.Count; index++)
			{
				if (backups.IsSignedOut || !string.IsNullOrWhiteSpace(await GetSiteId()))
				{
					_log.Info("Перебор копий остановлен. Состояние входа изменилось.");
					break;
				}
				using var attempt = Log.BeginScope(new Dictionary<string, object?> { ["attempt"] = index + 1 });
				_log.Info($"Проверка копии сессии {index + 1} из {candidates.Count}.", SessionDiagnostics.Cookies(candidates[index]));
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
				{
					_log.Info("Восстановление остановлено после ручного выхода.");
					break;
				}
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
		catch (SiteRefusalException)
		{
			refused = true;
			throw;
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
				if (!refused)
					await browser.NavigateAndWaitAsync(Home);
			}
		}
	}

	private async Task<Cookie[]> GetPwCookiesAsync() =>
		(await browser.GetCookiesAsync()).Where(c => PwNavigationPolicy.IsCookieDomain(c.Domain)).ToArray();

	private async Task SaveCookies(bool newLogin = false)
	{
		Account account = CurrentAccount;
		if (string.IsNullOrWhiteSpace(account?.SiteId))
			return;
		if (await GetSiteId() != account.SiteId)
		{
			_log.Info("Копия не обновлена. Аккаунт на странице не подтверждён.");
			return;
		}
		Cookie[] cookies = await GetPwCookiesAsync();
		if (cookies.Length == 0 || await GetSiteId() != account.SiteId)
		{
			_log.Warn(cookies.Length == 0 ? "Для сохранения нет cookies PW Online." : "Аккаунт сменился во время чтения cookies. Копия не обновлена.");
			return;
		}
		var backups = new SessionBackups(account, CookieFolder);
		await Task.Run(() => backups.Save(cookies, newLogin));
		_retryAfter.Remove(account.Id);
		if (!backups.IsSignedOut)
			_observedLogout = false;
	}
}
