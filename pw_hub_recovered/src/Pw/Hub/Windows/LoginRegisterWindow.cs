using System;
using System.CodeDom.Compiler;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using Pw.Hub.Services;

namespace Pw.Hub.Windows;

public class LoginRegisterWindow : Window, IComponentConnector
{
	private readonly ModulesApiClient _api;

	private bool _submitting;

	internal TextBox UsernameText;

	internal PasswordBox PasswordBox;

	internal CheckBox RememberCheck;

	internal Border ErrorBorder;

	internal TextBlock ErrorText;

	private bool _contentLoaded;

	public LoginRegisterWindow()
	{
		InitializeComponent();
		Title = "Вход в библиотеку модулей";
		_api = new ModulesApiClient();
	}

	private async void RegisterClick(object sender, RoutedEventArgs e)
	{
		await SubmitAsync(register: true);
	}

	private async void LoginClick(object sender, RoutedEventArgs e)
	{
		await SubmitAsync(register: false);
	}

	private async Task SubmitAsync(bool register)
	{
		if (_submitting)
		{
			return;
		}
		_submitting = true;
		try
		{
			string username = UsernameText.Text?.Trim() ?? string.Empty;
			string password = PasswordBox.Password ?? string.Empty;
			AuthResponse response = register
				? await _api.RegisterAsync(username, password)
				: await _api.LoginAsync(username, password);
			if (!IsVisible)
			{
				return;
			}
			if (string.IsNullOrWhiteSpace(response?.Token) || string.IsNullOrWhiteSpace(response.UserId))
			{
				ErrorText.Text = register ? "Регистрация не удалась" : "Вход не удался";
				ErrorBorder.Visibility = Visibility.Visible;
				return;
			}
			AuthState.Set(_api.Token, _api.CurrentUser, RememberCheck.IsChecked == true);
			DialogResult = true;
		}
		catch (Exception ex)
		{
			ErrorText.Text = ex.Message;
			ErrorBorder.Visibility = Visibility.Visible;
		}
		finally
		{
			_submitting = false;
		}
	}

	private void CancelClick(object sender, RoutedEventArgs e)
	{
		base.DialogResult = false;
		Close();
	}

	[DebuggerNonUserCode]
	[GeneratedCode("PresentationBuildTasks", "8.0.22.0")]
	public void InitializeComponent()
	{
		if (!_contentLoaded)
		{
			_contentLoaded = true;
			Uri resourceLocator = new Uri("/Pw.Hub;component/windows/loginregisterwindow.xaml", UriKind.Relative);
			Application.LoadComponent(this, resourceLocator);
		}
	}

	[DebuggerNonUserCode]
	[GeneratedCode("PresentationBuildTasks", "8.0.22.0")]
	[EditorBrowsable(EditorBrowsableState.Never)]
	void IComponentConnector.Connect(int connectionId, object target)
	{
		switch (connectionId)
		{
		case 1:
			UsernameText = (TextBox)target;
			break;
		case 2:
			PasswordBox = (PasswordBox)target;
			break;
		case 3:
			RememberCheck = (CheckBox)target;
			break;
		case 4:
			ErrorBorder = (Border)target;
			break;
		case 5:
			ErrorText = (TextBlock)target;
			break;
		case 6:
			((Button)target).Click += CancelClick;
			break;
		case 7:
			((Button)target).Click += RegisterClick;
			break;
		case 8:
			((Button)target).Click += LoginClick;
			break;
		default:
			_contentLoaded = true;
			break;
		}
	}
}
