using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace AttachTool
{
    /// <summary>Rounded white popups (confirm, NAS settings) in the look of the other tools' dialogs; self-contained, no host styles needed.</summary>
    public static class Dialogs
    {
        public static readonly Color Orange = Color.FromRgb(0xED, 0x7D, 0x31);
        static readonly Color Red = Color.FromRgb(0xC0, 0x00, 0x00);
        static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x59, 0x59, 0x59));

        const string PillXaml =
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>" +
            "<Border x:Name='Bd' Background='{TemplateBinding Background}' CornerRadius='15' Padding='18,7'>" +
            "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Border>" +
            "<ControlTemplate.Triggers>" +
            "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Opacity' Value='0.82'/></Trigger>" +
            "<Trigger Property='IsPressed' Value='True'><Setter TargetName='Bd' Property='Opacity' Value='0.65'/></Trigger>" +
            "<Trigger Property='IsEnabled' Value='False'><Setter TargetName='Bd' Property='Opacity' Value='0.4'/></Trigger>" +
            "</ControlTemplate.Triggers></ControlTemplate>";

        static ControlTemplate? pill;

        /// <summary>A rounded button; <paramref name="accent"/> fills it with the given colour, otherwise it is a light grey one.</summary>
        public static Button Pill(string text, Color? accent = null)
        {
            pill ??= (ControlTemplate)XamlReader.Parse(PillXaml);
            return new Button
            {
                Content = text, Template = pill, Cursor = Cursors.Hand, FontSize = 13, FontWeight = FontWeights.SemiBold,
                Background = new SolidColorBrush(accent ?? Color.FromRgb(0xEE, 0xEE, 0xEE)),
                Foreground = accent != null ? Brushes.White : Brushes.Black,
                Margin = new Thickness(8, 0, 0, 0), Focusable = false,
            };
        }

        static (Window win, StackPanel body) Shell(FrameworkElement host, string title, string glyph, bool danger, double width)
        {
            var owner = Window.GetWindow(host);
            var win = new Window
            {
                Owner = owner,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, SizeToContent = SizeToContent.WidthAndHeight,
                Topmost = owner?.Topmost ?? false,
                FontFamily = new FontFamily("Malgun Gothic, Segoe UI"), Foreground = Brushes.Black,
            };

            var tone = danger ? Red : Orange;
            var badge = new Border
            {
                Width = 36, Height = 36, CornerRadius = new CornerRadius(18),
                Background = new SolidColorBrush(Color.FromArgb(0x33, tone.R, tone.G, tone.B)),
                Child = new TextBlock
                {
                    Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 16, Foreground = new SolidColorBrush(tone),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(badge);
            header.Children.Add(new TextBlock
            {
                Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0),
            });

            var body = new StackPanel { Width = width };
            body.Children.Add(header);

            var scale = new ScaleTransform(0.94, 0.94);
            var card = new Border
            {
                Margin = new Thickness(18), Padding = new Thickness(22), CornerRadius = new CornerRadius(16),
                Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xBF, 0xBF, 0xBF)), BorderThickness = new Thickness(1),
                Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 4, Opacity = 0.25 },
                RenderTransform = scale, RenderTransformOrigin = new Point(0.5, 0.5), Opacity = 0, Child = body,
            };
            win.Content = card;
            win.Loaded += (_, _) =>
            {
                card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
                var s = new DoubleAnimation(0.94, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, s);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, s);
            };
            win.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not (TextBox or PasswordBox)) win.DragMove();
            };
            return (win, body);
        }

        public static bool Confirm(FrameworkElement host, string title, string message, string confirmText, bool danger = true)
        {
            var (win, body) = Shell(host, title, danger ? "" : "", danger, 340);
            body.Children.Add(new TextBlock { Text = message, Foreground = Muted, FontSize = 13.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0), LineHeight = 20 });

            bool result = false;
            var cancel = Pill("취소");
            var ok = Pill(confirmText, danger ? Red : Orange);
            cancel.Click += (_, _) => win.Close();
            ok.Click += (_, _) => { result = true; win.Close(); };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
            buttons.Children.Add(cancel);
            buttons.Children.Add(ok);
            body.Children.Add(buttons);
            win.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) win.Close();
                else if (e.Key == Key.Enter) { result = true; win.Close(); }
            };
            win.ShowDialog();
            return result;
        }

        public static void Info(FrameworkElement host, string title, string message)
        {
            var (win, body) = Shell(host, title, "", true, 380);
            body.Children.Add(new TextBlock { Text = message, Foreground = Muted, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0), LineHeight = 20 });
            var ok = Pill("확인", Orange);
            ok.Click += (_, _) => win.Close();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
            buttons.Children.Add(ok);
            body.Children.Add(buttons);
            win.KeyDown += (_, e) => { if (e.Key is Key.Escape or Key.Enter) win.Close(); };
            win.ShowDialog();
        }

        /// <summary>The NAS settings popup: upload folder address and login. Returns true when saved.</summary>
        public static bool NasSettingsDialog(FrameworkElement host)
        {
            var (win, body) = Shell(host, "NAS 설정", "", false, 420);

            var cred = NasSettings.LoadCredential();
            TextBox Field(string label, string value)
            {
                body.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = Muted, Margin = new Thickness(2, 14, 0, 5) });
                var box = new TextBox
                {
                    Text = value, FontSize = 13.5, Padding = new Thickness(10, 7, 10, 7), BorderBrush = new SolidColorBrush(Color.FromRgb(0xBF, 0xBF, 0xBF)),
                    BorderThickness = new Thickness(1), VerticalContentAlignment = VerticalAlignment.Center,
                };
                body.Children.Add(box);
                return box;
            }
            var urlBox = Field("업로드 폴더 주소 (WebDAV)", NasSettings.LoadUploadUrl());
            var userBox = Field("ID", cred?.User ?? "");

            body.Children.Add(new TextBlock { Text = "비밀번호", FontSize = 12, Foreground = Muted, Margin = new Thickness(2, 14, 0, 5) });
            var pwBox = new PasswordBox
            {
                FontSize = 13.5, Padding = new Thickness(10, 7, 10, 7), BorderBrush = new SolidColorBrush(Color.FromRgb(0xBF, 0xBF, 0xBF)),
                BorderThickness = new Thickness(1), VerticalContentAlignment = VerticalAlignment.Center,
            };
            body.Children.Add(pwBox);
            body.Children.Add(new TextBlock
            {
                Text = cred != null ? "비밀번호를 바꾸지 않으려면 비워 두세요." : "이 PC의 내 Windows 계정에서만 읽을 수 있게 암호화해 저장돼요(프로젝트 파일에는 저장되지 않아요).",
                FontSize = 11.5, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 6, 0, 0),
            });

            var status = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 12, 0, 0), Visibility = Visibility.Collapsed };
            body.Children.Add(status);

            string PasswordToUse() => pwBox.Password.Length > 0 ? pwBox.Password : (cred is { } c && c.User == userBox.Text.Trim() ? c.Password : "");

            bool saved = false;
            var test = Pill("연결 확인");
            var cancel = Pill("취소");
            var save = Pill("저장", Orange);
            cancel.Click += (_, _) => win.Close();
            test.Click += async (_, _) =>
            {
                string url = urlBox.Text.Trim();
                if (url.Length == 0 || userBox.Text.Trim().Length == 0) { Show("주소와 ID를 입력하세요.", false); return; }
                if (!url.EndsWith('/')) url += "/";
                test.IsEnabled = false;
                Show("확인 중...", null);
                try
                {
                    using var nas = new NasService();
                    nas.SetCredential(userBox.Text.Trim(), PasswordToUse());
                    nas.Configure(url);
                    await nas.TestFolderAsync(url);
                    Show("연결되었어요.", true);
                }
                catch (Exception ex) { Show(ex.Message, false); }
                finally { test.IsEnabled = true; }
            };
            save.Click += (_, _) =>
            {
                string url = urlBox.Text.Trim(), user = userBox.Text.Trim();
                if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
                { Show("업로드 폴더 주소를 http:// 또는 https:// 로 시작하는 WebDAV 주소로 입력하세요.", false); return; }
                if (user.Length == 0) { Show("ID를 입력하세요.", false); return; }
                string pw = PasswordToUse();
                if (pw.Length == 0) { Show("비밀번호를 입력하세요.", false); return; }
                try { NasSettings.Save(url, user, pw); }
                catch (Exception ex) { Show("저장하지 못했어요: " + ex.Message, false); return; }
                saved = true;
                win.Close();
            };

            void Show(string text, bool? ok)
            {
                status.Visibility = Visibility.Visible;
                status.Text = text;
                status.Foreground = ok == true ? new SolidColorBrush(Color.FromRgb(0x37, 0x56, 0x23)) : ok == false ? new SolidColorBrush(Red) : Muted;
            }

            var buttons = new DockPanel { Margin = new Thickness(0, 20, 0, 0), LastChildFill = false };
            DockPanel.SetDock(test, Dock.Left);
            test.Margin = new Thickness(0);
            DockPanel.SetDock(save, Dock.Right);
            DockPanel.SetDock(cancel, Dock.Right);
            buttons.Children.Add(test);
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);
            body.Children.Add(buttons);

            win.KeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };
            win.Loaded += (_, _) => (urlBox.Text.Length == 0 ? urlBox : userBox.Text.Length == 0 ? userBox : (Control)pwBox).Focus();
            win.ShowDialog();
            return saved;
        }
    }
}
