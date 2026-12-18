namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Newtonsoft.Json.Linq;
using SparkyEdit.Themes;
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Manages Hugging Face token storage and gated-repo access checks for SparkyEdit's AI installer.
/// Tokens are stored under <c>&lt;AiModelsRoot&gt;/cache/hf/token</c> so the isolated Python workers
/// and installer pick them up automatically via <c>HF_HOME</c>.
/// </summary>
internal static class AiHfAuth
{
    private static readonly HttpClient ApiHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    private static readonly HttpClient NoRedirectHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    static AiHfAuth()
    {
        ApiHttp.DefaultRequestHeaders.UserAgent.ParseAdd("SparkyEdit/1.0");
        NoRedirectHttp.DefaultRequestHeaders.UserAgent.ParseAdd("SparkyEdit/1.0");
    }

    public static string GetTokenPath() =>
        Path.Combine(SparkyPaths.AiModelsRoot, "cache", "hf", "token");

    public static string? TryReadToken()
    {
        string? envToken = Environment.GetEnvironmentVariable("HF_TOKEN");
        if (!string.IsNullOrWhiteSpace(envToken))
            return envToken.Trim();

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates =
        [
            GetTokenPath(),
            Path.Combine(home, ".cache", "huggingface", "token"),
            Path.Combine(home, ".huggingface", "token"),
        ];

        foreach (string path in candidates)
        {
            try
            {
                if (File.Exists(path))
                {
                    string raw = File.ReadAllText(path, Encoding.UTF8).Trim();
                    if (!string.IsNullOrWhiteSpace(raw))
                        return raw;
                }
            }
            catch { }
        }
        return null;
    }

    public static bool HasToken() => !string.IsNullOrWhiteSpace(TryReadToken());

    public static void SaveToken(string token)
    {
        string trimmed = token.Trim();
        string path = GetTokenPath();
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllText(path, trimmed, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch { }
        }
    }

    public static void ClearToken()
    {
        try
        {
            string path = GetTokenPath();
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    public static void OpenUrl(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open", url) { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo("xdg-open", url) { UseShellExecute = false });
        }
        catch { }
    }

    public static async Task<(bool Ok, string? Username, bool NeedsLicense, string? ErrorMessage)> VerifyAccessAsync(
        string token,
        string? gatedRepoId,
        CancellationToken ct = default)
    {
        string trimmed = token.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return (false, null, false, "Please paste your Hugging Face access token.");

        try
        {
            using var whoamiReq = new HttpRequestMessage(HttpMethod.Get, "https://huggingface.co/api/whoami-v2");
            whoamiReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmed);

            using HttpResponseMessage whoamiResp = await ApiHttp.SendAsync(whoamiReq, ct).ConfigureAwait(true);
            int whoamiCode = (int)whoamiResp.StatusCode;
            if (whoamiCode is 401 or 403)
                return (false, null, false, "Invalid token. Please paste a valid Read token from Hugging Face (starts with hf_).");

            if (!whoamiResp.IsSuccessStatusCode)
                return (false, null, false, $"Could not reach Hugging Face (HTTP {whoamiCode}). Check your internet connection and try again.");

            string json = await whoamiResp.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
            string? username = null;
            try
            {
                username = (string?)JObject.Parse(json)["name"];
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(gatedRepoId))
            {
                string checkUrl = $"https://huggingface.co/{gatedRepoId}/resolve/main/model_index.json";
                using var headReq = new HttpRequestMessage(HttpMethod.Head, checkUrl);
                headReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmed);

                using HttpResponseMessage headResp = await NoRedirectHttp.SendAsync(headReq, ct).ConfigureAwait(true);
                int headCode = (int)headResp.StatusCode;
                if (headCode is 401 or 403)
                {
                    string who = string.IsNullOrWhiteSpace(username) ? "Hugging Face user" : username;
                    return (
                        false,
                        username,
                        true,
                        $"Signed in as {who}, but access to {gatedRepoId} isn't enabled yet. Click Step 1 above to accept the license, then click Save again.");
                }

                if (headCode < 200 || headCode >= 400)
                {
                    return (false, username, false, $"Could not verify access to {gatedRepoId} (HTTP {headCode}). Please try again.");
                }
            }

            return (true, username, false, null);
        }
        catch (Exception ex)
        {
            return (false, null, false, $"Could not verify token: {ex.Message}");
        }
    }
}

/// <summary>
/// Two-step modal dialog that lets users accept a gated Hugging Face model's license
/// and paste a read-only access token without using a terminal.
/// </summary>
internal static class AiHfAuthDialog
{
    public static async Task<bool> ShowAsync(Window? owner, string? modelTitle = null, string? gatedRepoId = null)
    {
        if (owner == null)
            return false;

        bool saved = false;
        bool busy = false;

        var dialog = new Window
        {
            Title = modelTitle != null ? $"Unlock {modelTitle}" : "Hugging Face Account",
            Width = 510,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[1],
        };

        var icon = StartupIcons.Make(StartupIcons.Sparkles, ThemeColors.Primary[9], 22);
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 2, 12, 0);

        string subtitleText = gatedRepoId != null
            ? $"{gatedRepoId} is a free gated model on Hugging Face. Complete these quick steps once to download it:"
            : "Connect a free Read-Only Hugging Face token so SparkyEdit can download gated AI models:";

        var headerText = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock
                {
                    Text = modelTitle != null ? $"Unlock {modelTitle}" : "Hugging Face Account",
                    FontSize = 15,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ThemeColors.Neutral[15],
                },
                new TextBlock
                {
                    Text = subtitleText,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = ThemeColors.Neutral[10],
                },
            },
        };

        var header = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        header.Children.Add(icon);
        header.Children.Add(headerText);

        var contentStack = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 14,
        };
        contentStack.Children.Add(header);

        if (!string.IsNullOrWhiteSpace(gatedRepoId))
        {
            var openRepoBtn = MakeButton(
                $"Open {gatedRepoId} in Browser",
                fill: ThemeColors.Neutral[3],
                fillHover: ThemeColors.Neutral[4],
                fillPressed: ThemeColors.Neutral[5],
                border: ThemeColors.Neutral[5],
                foreground: ThemeColors.Neutral[14],
                bold: false);
            openRepoBtn.HorizontalAlignment = HorizontalAlignment.Left;
            openRepoBtn.Click += (_, _) => AiHfAuth.OpenUrl($"https://huggingface.co/{gatedRepoId}");

            contentStack.Children.Add(MakeStepCard(
                "1. Accept the model license",
                "Opens Hugging Face in your browser — sign in and click \"Agree and access repository\".",
                openRepoBtn));
        }

        string step2Title = !string.IsNullOrWhiteSpace(gatedRepoId)
            ? "2. Paste a free Read-Only access token"
            : "1. Paste a free Read-Only access token";

        var createTokenBtn = MakeButton(
            "Create Free Token in Browser",
            fill: ThemeColors.Neutral[3],
            fillHover: ThemeColors.Neutral[4],
            fillPressed: ThemeColors.Neutral[5],
            border: ThemeColors.Neutral[5],
            foreground: ThemeColors.Neutral[14],
            bold: false);
        createTokenBtn.HorizontalAlignment = HorizontalAlignment.Left;
        createTokenBtn.Click += (_, _) => AiHfAuth.OpenUrl("https://huggingface.co/settings/tokens/new?tokenType=read&name=SparkyEdit");

        var tokenBox = new TextBox
        {
            PasswordChar = '•',
            PlaceholderText = "hf_...",
            Text = AiHfAuth.TryReadToken() ?? string.Empty,
            FontSize = 12,
            Height = 34,
            Background = ThemeColors.Neutral[0],
            Foreground = ThemeColors.Neutral[15],
            BorderBrush = ThemeColors.Neutral[5],
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6),
        };

        var step2Content = new StackPanel
        {
            Spacing = 8,
            Children = { createTokenBtn, tokenBox },
        };

        contentStack.Children.Add(MakeStepCard(
            step2Title,
            "Click below to create a Read token on Hugging Face, copy it, and paste it here.",
            step2Content));

        var statusText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
            Foreground = ThemeColors.Danger[11],
        };
        contentStack.Children.Add(statusText);

        var signOutBtn = MakeButton(
            "Sign out",
            fill: ThemeColors.Danger[1],
            fillHover: ThemeColors.Danger[3],
            fillPressed: ThemeColors.Danger[2],
            border: ThemeColors.Danger[3],
            foreground: ThemeColors.Danger[10],
            bold: false);
        signOutBtn.IsVisible = AiHfAuth.HasToken();

        var cancelBtn = MakeButton(
            "Cancel",
            fill: ThemeColors.Neutral[3],
            fillHover: ThemeColors.Neutral[4],
            fillPressed: ThemeColors.Neutral[5],
            border: ThemeColors.Neutral[5],
            foreground: ThemeColors.Neutral[13],
            bold: false);
        cancelBtn.Click += (_, _) =>
        {
            if (!busy)
                dialog.Close();
        };

        var saveBtn = MakeButton(
            modelTitle != null ? "Save & Download" : "Save Token",
            fill: ThemeColors.Primary[8],
            fillHover: ThemeColors.Primary[9],
            fillPressed: ThemeColors.Primary[7],
            border: Brushes.Transparent,
            foreground: ThemeColors.OnStrong,
            bold: true);

        signOutBtn.Click += (_, _) =>
        {
            if (busy)
                return;
            AiHfAuth.ClearToken();
            tokenBox.Text = string.Empty;
            signOutBtn.IsVisible = false;
            statusText.Foreground = ThemeColors.Neutral[11];
            statusText.Text = "Saved Hugging Face token removed.";
            statusText.IsVisible = true;
        };

        async Task SubmitAsync()
        {
            if (busy)
                return;

            string token = (tokenBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(token))
            {
                statusText.Foreground = ThemeColors.Danger[11];
                statusText.Text = "Please paste your Hugging Face access token first.";
                statusText.IsVisible = true;
                tokenBox.Focus();
                return;
            }

            busy = true;
            saveBtn.IsEnabled = false;
            cancelBtn.IsEnabled = false;
            signOutBtn.IsEnabled = false;
            tokenBox.IsEnabled = false;
            statusText.Foreground = ThemeColors.Neutral[11];
            statusText.Text = "Verifying with Hugging Face...";
            statusText.IsVisible = true;

            (bool ok, _, _, string? err) = await AiHfAuth.VerifyAccessAsync(token, gatedRepoId).ConfigureAwait(true);

            busy = false;
            saveBtn.IsEnabled = true;
            cancelBtn.IsEnabled = true;
            signOutBtn.IsEnabled = true;
            tokenBox.IsEnabled = true;

            if (!ok)
            {
                statusText.Foreground = ThemeColors.Danger[11];
                statusText.Text = err ?? "Verification failed.";
                statusText.IsVisible = true;
                return;
            }

            AiHfAuth.SaveToken(token);
            saved = true;
            dialog.Close();
        }

        saveBtn.Click += async (_, _) => await SubmitAsync();
        tokenBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await SubmitAsync();
            }
        };

        var rightButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancelBtn, saveBtn },
        };

        var footer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
        };
        Grid.SetColumn(signOutBtn, 0);
        Grid.SetColumn(rightButtons, 1);
        footer.Children.Add(signOutBtn);
        footer.Children.Add(rightButtons);
        contentStack.Children.Add(footer);

        dialog.Content = contentStack;

        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !busy)
            {
                dialog.Close();
                e.Handled = true;
            }
        };
        dialog.Opened += (_, _) => tokenBox.Focus();

        await dialog.ShowDialog(owner);
        return saved;
    }

    private static Border MakeStepCard(string title, string description, Control actionControl) =>
        new()
        {
            CornerRadius = new CornerRadius(8),
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = title,
                        FontSize = 12.5,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = ThemeColors.Neutral[14],
                    },
                    new TextBlock
                    {
                        Text = description,
                        FontSize = 11.5,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = ThemeColors.Neutral[10],
                    },
                    actionControl,
                },
            },
        };

    private static Button MakeButton(
        string text,
        IBrush fill,
        IBrush fillHover,
        IBrush fillPressed,
        IBrush border,
        IBrush foreground,
        bool bold)
    {
        var btn = new Button
        {
            Content = new TextBlock
            {
                Text = text,
                FontSize = 12,
                FontWeight = bold ? FontWeight.SemiBold : FontWeight.Medium,
                Foreground = foreground,
                VerticalAlignment = VerticalAlignment.Center,
            },
            Padding = new Thickness(12, 0),
            Height = 32,
            MinHeight = 32,
            CornerRadius = new CornerRadius(7),
            Background = fill,
            Foreground = foreground,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        btn.Resources["ButtonBackground"] = fill;
        btn.Resources["ButtonBackgroundPointerOver"] = fillHover;
        btn.Resources["ButtonBackgroundPressed"] = fillPressed;
        btn.Resources["ButtonBorderBrush"] = border;
        btn.Resources["ButtonBorderBrushPointerOver"] = border;
        btn.Resources["ButtonBorderBrushPressed"] = border;
        btn.Resources["ButtonForeground"] = foreground;
        btn.Resources["ButtonForegroundPointerOver"] = foreground;
        btn.Resources["ButtonForegroundPressed"] = foreground;
        return btn;
    }
}
