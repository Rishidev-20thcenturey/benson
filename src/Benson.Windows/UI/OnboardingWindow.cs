using System.ComponentModel;
using System.Diagnostics;
using Benson.Core.Abstractions;
using Benson.Core.Audio;
using Benson.Core.Models;
using Benson.Core.Networking;
using Benson.Core.Security;
using Benson.Core.State;
using Wpf = System.Windows;
using WpfControls = System.Windows.Controls;
using WpfInput = System.Windows.Input;
using WpfMedia = System.Windows.Media;
using WpfShapes = System.Windows.Shapes;

namespace Benson.Windows.UI;

/// <summary>
/// Compact first-run and required voice-pack setup window for Benson on Windows.
/// Matches the neutral dark aesthetic and ensures Silero VAD + Parakeet are installed before first use
/// (unless the user explicitly selects OpenAI or Groq cloud transcription, or hits a download failure).
/// </summary>
internal sealed class OnboardingWindow : Wpf.Window
{
    private static readonly WpfMedia.SolidColorBrush BgBrush = WpfHelpers.HexBrush("#FF0E0E0E");
    private static readonly WpfMedia.SolidColorBrush CardBrush = WpfHelpers.HexBrush("#FF181818");
    private static readonly WpfMedia.SolidColorBrush CardBorderBrush = WpfHelpers.HexBrush("#1AFFFFFF");
    private static readonly WpfMedia.SolidColorBrush SegmentTrackBrush = WpfHelpers.HexBrush("#14FFFFFF");
    private static readonly WpfMedia.SolidColorBrush SegmentActiveBrush = WpfHelpers.HexBrush("#FF2E2E2E");
    private static readonly WpfMedia.SolidColorBrush PrimaryBgBrush = WpfHelpers.HexBrush("#FFFFFFFF");
    private static readonly WpfMedia.SolidColorBrush PrimaryHoverBrush = WpfHelpers.HexBrush("#FFE6E6E6");
    private static readonly WpfMedia.SolidColorBrush PrimaryFgBrush = WpfHelpers.HexBrush("#FF0E0E0E");
    private static readonly WpfMedia.SolidColorBrush MutedBgBrush = WpfHelpers.HexBrush("#22FFFFFF");
    private static readonly WpfMedia.SolidColorBrush MutedFgBrush = WpfHelpers.HexBrush("#D6FFFFFF");
    private static readonly WpfMedia.SolidColorBrush DotActiveBrush = WpfHelpers.HexBrush("#E6FFFFFF");
    private static readonly WpfMedia.SolidColorBrush DotInactiveBrush = WpfHelpers.HexBrush("#2EFFFFFF");

    private readonly AppState _state;
    private readonly ISecretStore _secrets;
    private readonly Func<Task> _onDownloadParakeet;
    private readonly Func<Task> _onDownloadSileroVad;
    private readonly Action _onRefreshPermissions;
    private readonly Action? _onStartBackgroundVoiceDownload;
    private readonly int _initialStep;

    private readonly WpfControls.StackPanel _dotsPanel;
    private readonly WpfShapes.Ellipse[] _dots = new WpfShapes.Ellipse[2];
    private readonly WpfControls.ContentControl _bodyHost;

    // Step state (0=welcome, 1=provider, 2=voice pack, 3=done)
    private int _step;
    private LLMProviderChoice _provider;
    private string _pendingApiKey = string.Empty;
    private string _localUrl;
    private string _localModel;
    private string? _keyError;
    private bool _allowContinueDespiteKeyProblem;
    private bool _isValidatingKey;
    private int _validationGeneration;
    private CancellationTokenSource? _validationCts;

    private bool _useCloudStt;
    private STTProviderMode _cloudStt;
    private string _pendingGroqKey = string.Empty;
    private bool _isDownloading;
    private bool _downloadFailed;
    private string? _downloadError;
    private bool _closed;

    // Live-updated controls on step 1
    private readonly List<WpfControls.Button> _providerTabBtns = [];
    private WpfControls.PasswordBox? _providerKeyBox;
    private WpfControls.TextBlock? _providerErrorText;
    private WpfControls.Button? _providerPrimaryBtn;
    private WpfControls.Button? _providerBackBtn;

    // Live-updated controls on step 2 (avoid rebuilding TextBox/PasswordBox on every PropertyChanged)
    private WpfControls.TextBlock? _sileroBadge;
    private WpfControls.TextBlock? _parakeetBadge;
    private WpfControls.TextBlock? _parakeetDetail;
    private WpfControls.ProgressBar? _voiceProgressBar;
    private WpfControls.TextBlock? _downloadErrorText;
    private WpfControls.Button? _voicePrimaryBtn;
    private WpfControls.Button? _voiceBackBtn;
    private WpfControls.Button? _voiceFallbackBtn;
    private WpfControls.Button? _voiceModeToggleBtn;
    private WpfControls.TextBlock? _micStatusText;
    private readonly List<WpfControls.Button> _parakeetChoiceBtns = [];

    public bool BackgroundVoiceDownloadRequested { get; private set; }

    public OnboardingWindow(
        AppState state,
        ISecretStore secrets,
        Func<Task> onDownloadParakeet,
        Func<Task> onDownloadSileroVad,
        Action onRefreshPermissions,
        int startStep = 0,
        Action? onStartBackgroundVoiceDownload = null)
    {
        _state = state;
        _secrets = secrets;
        _onDownloadParakeet = onDownloadParakeet;
        _onDownloadSileroVad = onDownloadSileroVad;
        _onRefreshPermissions = onRefreshPermissions;
        _onStartBackgroundVoiceDownload = onStartBackgroundVoiceDownload;
        _initialStep = Math.Clamp(startStep, 0, 2);
        _step = _initialStep;

        _provider = _state.ProviderChoice is LLMProviderChoice.OpenAI or LLMProviderChoice.OpenRouter or LLMProviderChoice.Custom
            ? _state.ProviderChoice
            : LLMProviderChoice.Anthropic;
        bool isLocal = CustomOpenAIClient.ResolvedEndpointUrl(_state.CustomBaseUrl) is { } uri &&
                       CustomOpenAIClient.IsLocalEndpoint(uri);
        _localUrl = isLocal ? _state.CustomBaseUrl : "http://127.0.0.1:11434/v1";
        _localModel = isLocal && !string.IsNullOrWhiteSpace(_state.CustomModelId)
            ? _state.CustomModelId
            : "qwen2.5vl:7b";
        _useCloudStt = _state.SttMode is STTProviderMode.OpenAI or STTProviderMode.Groq;
        _cloudStt = _state.SttMode == STTProviderMode.Groq ? STTProviderMode.Groq : STTProviderMode.OpenAI;

        Title = "Benson Setup";
        Width = 460;
        Height = 552;
        WindowStartupLocation = Wpf.WindowStartupLocation.CenterScreen;
        AllowsTransparency = true;
        WindowStyle = Wpf.WindowStyle.None;
        Background = WpfHelpers.TransparentBrush;
        ResizeMode = Wpf.ResizeMode.NoResize;
        ShowInTaskbar = true;
        FontFamily = WpfHelpers.UiFont;
        Foreground = WpfHelpers.TextPrimaryBrush;

        WpfHelpers.SetStealthExcludeFromCapture(this, true);

        var rootGrid = new WpfControls.Grid();
        rootGrid.RowDefinitions.Add(new WpfControls.RowDefinition { Height = Wpf.GridLength.Auto });
        rootGrid.RowDefinitions.Add(new WpfControls.RowDefinition { Height = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });

        // Top bar (progress dots + close button)
        var topBar = new WpfControls.Grid { Height = 26, Margin = new Wpf.Thickness(0, 0, 0, 4) };
        topBar.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(28) });
        topBar.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        topBar.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(28) });

        _dotsPanel = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Horizontal,
            HorizontalAlignment = Wpf.HorizontalAlignment.Center,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };
        for (int i = 0; i < _dots.Length; i++)
        {
            var dot = new WpfShapes.Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = DotInactiveBrush,
                Margin = new Wpf.Thickness(3.5, 0, 3.5, 0)
            };
            _dots[i] = dot;
            _dotsPanel.Children.Add(dot);
        }
        WpfControls.Grid.SetColumn(_dotsPanel, 1);
        topBar.Children.Add(_dotsPanel);

        var closeBtn = WpfHelpers.MakeModernButton(
            content: "\u00D7",
            onClick: Close,
            cornerRadius: 12,
            padding: new Wpf.Thickness(0),
            background: WpfHelpers.TransparentBrush,
            hoverBackground: WpfHelpers.HexBrush("#1EFFFFFF"),
            foreground: WpfHelpers.TextSecondaryBrush,
            borderBrush: WpfHelpers.TransparentBrush,
            fontSize: 15,
            focusable: false);
        closeBtn.Width = 24;
        closeBtn.Height = 24;
        closeBtn.HorizontalAlignment = Wpf.HorizontalAlignment.Right;
        WpfControls.Grid.SetColumn(closeBtn, 2);
        topBar.Children.Add(closeBtn);

        WpfControls.Grid.SetRow(topBar, 0);
        rootGrid.Children.Add(topBar);

        _bodyHost = new WpfControls.ContentControl
        {
            HorizontalContentAlignment = Wpf.HorizontalAlignment.Stretch,
            VerticalContentAlignment = Wpf.VerticalAlignment.Stretch
        };
        WpfControls.Grid.SetRow(_bodyHost, 1);
        rootGrid.Children.Add(_bodyHost);

        var shell = WpfHelpers.MakeRoundedBorder(
            child: rootGrid,
            cornerRadius: 18,
            background: BgBrush,
            borderBrush: CardBorderBrush,
            borderThickness: 1.0,
            padding: new Wpf.Thickness(28, 14, 28, 26),
            effect: WpfHelpers.MakeShadow(blurRadius: 24, shadowDepth: 8, opacity: 0.48));
        shell.Margin = new Wpf.Thickness(12);
        shell.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton == WpfInput.MouseButton.Left &&
                e.OriginalSource is not WpfControls.TextBox &&
                e.OriginalSource is not WpfControls.PasswordBox)
            {
                try { DragMove(); } catch { }
            }
        };

        Content = shell;
        _state.PropertyChanged += OnStatePropertyChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            CancelKeyValidation();
            _state.PropertyChanged -= OnStatePropertyChanged;
        };

        RenderStep();
    }

    private void OnStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed) return;
        if (e.PropertyName is not (nameof(AppState.IsParakeetInstalled)
            or nameof(AppState.IsParakeetDownloading)
            or nameof(AppState.ParakeetStatusNote)
            or nameof(AppState.ParakeetModelChoice)
            or nameof(AppState.IsSileroVadInstalled)
            or nameof(AppState.IsSileroVadDownloading)
            or nameof(AppState.HasOpenAIKey)
            or nameof(AppState.HasOpenRouterKey)
            or nameof(AppState.HasGroqKey)
            or nameof(AppState.HasAnthropicKey)
            or nameof(AppState.Permissions)))
        {
            return;
        }

        void Update()
        {
            if (_closed) return;
            if (_step == 2) RefreshVoiceStepVisuals();
        }

        if (Dispatcher.CheckAccess()) Update();
        else Dispatcher.BeginInvoke(Update);
    }

    private void ClearVoiceStepRefs()
    {
        _providerTabBtns.Clear();
        _providerKeyBox = null;
        _providerErrorText = null;
        _providerPrimaryBtn = null;
        _providerBackBtn = null;
        _sileroBadge = null;
        _parakeetBadge = null;
        _parakeetDetail = null;
        _voiceProgressBar = null;
        _downloadErrorText = null;
        _voicePrimaryBtn = null;
        _voiceBackBtn = null;
        _voiceFallbackBtn = null;
        _voiceModeToggleBtn = null;
        _micStatusText = null;
        _parakeetChoiceBtns.Clear();
    }

    private void CancelKeyValidation()
    {
        _validationGeneration++;
        _isValidatingKey = false;
        var cts = _validationCts;
        _validationCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    private void GoTo(int next)
    {
        _step = next;
        RenderStep();
    }

    private void RenderStep()
    {
        ClearVoiceStepRefs();
        _dotsPanel.Visibility = _initialStep == 0 && _step is 1 or 2
            ? Wpf.Visibility.Visible
            : Wpf.Visibility.Collapsed;
        _dots[0].Fill = _step >= 1 ? DotActiveBrush : DotInactiveBrush;
        _dots[1].Fill = _step >= 2 ? DotActiveBrush : DotInactiveBrush;

        _bodyHost.Content = _step switch
        {
            0 => BuildWelcomeStep(),
            1 => BuildProviderStep(),
            2 => BuildVoicePackStep(),
            _ => BuildDoneStep()
        };
    }

    private Wpf.UIElement BuildWelcomeStep()
    {
        var grid = new WpfControls.Grid();
        grid.RowDefinitions.Add(new WpfControls.RowDefinition { Height = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        grid.RowDefinitions.Add(new WpfControls.RowDefinition { Height = Wpf.GridLength.Auto });

        var center = new WpfControls.StackPanel
        {
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            HorizontalAlignment = Wpf.HorizontalAlignment.Center
        };
        var orb = BuildOrb(complete: false);
        orb.Margin = new Wpf.Thickness(0, 0, 0, 22);
        center.Children.Add(orb);
        center.Children.Add(new WpfControls.TextBlock
        {
            Text = "Meet Benson",
            FontFamily = WpfHelpers.DisplayFont,
            FontSize = 27,
            FontWeight = Wpf.FontWeights.SemiBold,
            HorizontalAlignment = Wpf.HorizontalAlignment.Center
        });
        center.Children.Add(new WpfControls.TextBlock
        {
            Text = "Hands-free voice control for Windows.\nLocal speech, your own API key.",
            FontSize = 13.5,
            Foreground = WpfHelpers.TextSecondaryBrush,
            TextAlignment = Wpf.TextAlignment.Center,
            LineHeight = 20,
            Margin = new Wpf.Thickness(0, 9, 0, 0)
        });
        WpfControls.Grid.SetRow(center, 0);
        grid.Children.Add(center);

        var startBtn = MakePrimaryPill("Get Started", () => GoTo(1), highlighted: true);
        WpfControls.Grid.SetRow(startBtn, 1);
        grid.Children.Add(startBtn);
        return grid;
    }

    private Wpf.UIElement BuildProviderStep()
    {
        var grid = new WpfControls.Grid();
        grid.RowDefinitions.Add(new WpfControls.RowDefinition { Height = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        grid.RowDefinitions.Add(new WpfControls.RowDefinition { Height = Wpf.GridLength.Auto });

        var stack = new WpfControls.StackPanel { Margin = new Wpf.Thickness(0, 18, 0, 0) };
        stack.Children.Add(MakeStepHeader(
            "Connect a model",
            "Tuned best for Claude Haiku 5.5. Local models are experimental."));

        // Segmented control (Anthropic | OpenAI | OpenRouter | Local)
        var segGrid = new WpfControls.Grid();
        segGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        segGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        segGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        segGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        var options = new[]
        {
            (Choice: LLMProviderChoice.Anthropic, Label: "Anthropic"),
            (Choice: LLMProviderChoice.OpenAI, Label: "OpenAI"),
            (Choice: LLMProviderChoice.OpenRouter, Label: "OpenRouter"),
            (Choice: LLMProviderChoice.Custom, Label: "Local")
        };
        for (int i = 0; i < options.Length; i++)
        {
            var opt = options[i];
            bool active = _provider == opt.Choice;
            var btn = WpfHelpers.MakeModernButton(
                content: opt.Label,
                onClick: () =>
                {
                    if (_isValidatingKey) return;
                    CancelKeyValidation();
                    _provider = opt.Choice;
                    _pendingApiKey = string.Empty;
                    _keyError = null;
                    _allowContinueDespiteKeyProblem = false;
                    RenderStep();
                },
                cornerRadius: 15,
                padding: new Wpf.Thickness(0, 5, 0, 5),
                background: active ? SegmentActiveBrush : WpfHelpers.TransparentBrush,
                hoverBackground: active ? SegmentActiveBrush : WpfHelpers.HexBrush("#18FFFFFF"),
                foreground: active ? WpfHelpers.WhiteBrush : WpfHelpers.TextSecondaryBrush,
                borderBrush: WpfHelpers.TransparentBrush,
                fontSize: 11.5,
                fontWeight: active ? Wpf.FontWeights.SemiBold : Wpf.FontWeights.Medium);
            btn.Height = 30;
            WpfControls.Grid.SetColumn(btn, i);
            segGrid.Children.Add(btn);
            _providerTabBtns.Add(btn);
        }
        var segWrap = WpfHelpers.MakeRoundedBorder(segGrid, cornerRadius: 18, background: SegmentTrackBrush, padding: new Wpf.Thickness(3));
        segWrap.Margin = new Wpf.Thickness(0, 22, 0, 0);
        stack.Children.Add(segWrap);

        bool alreadySaved = IsSelectedProviderSaved();

        if (_provider == LLMProviderChoice.Custom)
        {
            var urlLabel = new WpfControls.TextBlock { Text = "Endpoint URL", FontSize = 11.5, Foreground = WpfHelpers.TextSecondaryBrush, Margin = new Wpf.Thickness(0, 18, 0, 5) };
            var (urlCont, urlBox, _) = WpfHelpers.MakeDarkTextBox("http://127.0.0.1:11434/v1", _localUrl, fontSize: 12.5, height: 36);
            urlBox.TextChanged += (_, _) => { _localUrl = urlBox.Text; RefreshProviderStepVisuals(); };

            var modelLabel = new WpfControls.TextBlock { Text = "Model ID", FontSize = 11.5, Foreground = WpfHelpers.TextSecondaryBrush, Margin = new Wpf.Thickness(0, 12, 0, 5) };
            var (modelCont, modelBox, _) = WpfHelpers.MakeDarkTextBox("qwen2.5vl:7b", _localModel, fontSize: 12.5, height: 36);
            modelBox.TextChanged += (_, _) => { _localModel = modelBox.Text; RefreshProviderStepVisuals(); };

            stack.Children.Add(urlLabel);
            stack.Children.Add(urlCont);
            stack.Children.Add(modelLabel);
            stack.Children.Add(modelCont);
            stack.Children.Add(new WpfControls.TextBlock
            {
                Text = "Experimental. No API key needed for localhost (Ollama, LM Studio). Tuned for Claude Haiku 5.5; smaller local models miss clicks more often.",
                FontSize = 11.2,
                Foreground = WpfHelpers.AccentAmberBrush,
                TextWrapping = Wpf.TextWrapping.Wrap,
                Margin = new Wpf.Thickness(0, 8, 0, 0)
            });
        }
        else
        {
            string name = _provider switch
            {
                LLMProviderChoice.Anthropic => "Anthropic",
                LLMProviderChoice.OpenAI => "OpenAI",
                LLMProviderChoice.OpenRouter => "OpenRouter",
                _ => "Provider"
            };
            string ph = _provider switch
            {
                LLMProviderChoice.Anthropic => "sk-ant-api03-...",
                LLMProviderChoice.OpenAI => "sk-proj-...",
                LLMProviderChoice.OpenRouter => "sk-or-v1-...",
                _ => "API key"
            };
            string hint = _provider switch
            {
                LLMProviderChoice.Anthropic => "Recommended. Benson is tuned for Claude Haiku 5.5.",
                LLMProviderChoice.OpenAI => "Uses GPT-6 Luna. Benson is tuned best for Claude Haiku 5.5.",
                LLMProviderChoice.OpenRouter => "Defaults to anthropic/claude-haiku-5.5. Change models anytime in Settings.",
                _ => string.Empty
            };

            stack.Children.Add(new WpfControls.TextBlock
            {
                Text = $"{name} API key",
                FontSize = 11.5,
                Foreground = WpfHelpers.TextSecondaryBrush,
                Margin = new Wpf.Thickness(0, 20, 0, 6)
            });

            if (alreadySaved)
            {
                var savedRow = new WpfControls.TextBlock
                {
                    Text = "\u2713 Saved in Windows Credential Manager",
                    FontSize = 12.5,
                    Foreground = WpfHelpers.AccentGreenBrush,
                    VerticalAlignment = Wpf.VerticalAlignment.Center
                };
                var savedCard = WpfHelpers.MakeRoundedBorder(savedRow, cornerRadius: 9, background: CardBrush, borderBrush: CardBorderBrush, borderThickness: 0.85, padding: new Wpf.Thickness(12, 9, 12, 9));
                stack.Children.Add(savedCard);
            }
            else
            {
                var (pbCont, pb, _) = WpfHelpers.MakeDarkPasswordBox(ph, fontSize: 12.5, height: 38);
                pb.FontFamily = WpfHelpers.MonoFont;
                _providerKeyBox = pb;
                pb.PasswordChanged += (_, _) =>
                {
                    _pendingApiKey = pb.Password ?? string.Empty;
                    if (_allowContinueDespiteKeyProblem || _keyError is not null || _isValidatingKey)
                    {
                        CancelKeyValidation();
                        _allowContinueDespiteKeyProblem = false;
                        _keyError = null;
                    }
                    RefreshProviderStepVisuals();
                };
                stack.Children.Add(pbCont);
            }

            stack.Children.Add(new WpfControls.TextBlock
            {
                Text = hint,
                FontSize = 11.5,
                Foreground = WpfHelpers.TextMutedBrush,
                TextWrapping = Wpf.TextWrapping.Wrap,
                Margin = new Wpf.Thickness(0, 7, 0, 0)
            });
        }

        _providerErrorText = new WpfControls.TextBlock
        {
            Text = _keyError ?? string.Empty,
            FontSize = 11.5,
            Foreground = WpfHelpers.AccentAmberBrush,
            TextWrapping = Wpf.TextWrapping.Wrap,
            Margin = new Wpf.Thickness(0, 10, 0, 0),
            Visibility = string.IsNullOrEmpty(_keyError) ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible
        };
        stack.Children.Add(_providerErrorText);

        WpfControls.Grid.SetRow(stack, 0);
        grid.Children.Add(stack);

        var footerStack = new WpfControls.StackPanel();
        footerStack.Children.Add(new WpfControls.TextBlock
        {
            Text = "Stored in Windows Credential Manager. Sent only to your provider.",
            FontSize = 11,
            Foreground = WpfHelpers.TextMutedBrush,
            Margin = new Wpf.Thickness(0, 0, 0, 14)
        });
        _providerPrimaryBtn = MakePrimaryPill(alreadySaved ? "Continue" : "Skip for now", CommitProviderAndContinue, highlighted: true);
        footerStack.Children.Add(MakeFooterRow(() =>
        {
            if (_isValidatingKey) return;
            CancelKeyValidation();
            GoTo(0);
        }, _providerPrimaryBtn, out _providerBackBtn));
        WpfControls.Grid.SetRow(footerStack, 1);
        grid.Children.Add(footerStack);

        RefreshProviderStepVisuals();
        return grid;
    }

    private void RefreshProviderStepVisuals()
    {
        if (_providerErrorText is not null)
        {
            _providerErrorText.Text = _keyError ?? string.Empty;
            _providerErrorText.Visibility = string.IsNullOrWhiteSpace(_keyError)
                ? Wpf.Visibility.Collapsed
                : Wpf.Visibility.Visible;
        }

        foreach (var b in _providerTabBtns)
            b.IsEnabled = !_isValidatingKey;

        if (_providerKeyBox is not null)
            _providerKeyBox.IsEnabled = !_isValidatingKey;

        if (_providerBackBtn is not null)
            _providerBackBtn.IsEnabled = !_isValidatingKey;

        if (_providerPrimaryBtn is not null)
        {
            bool ready = IsSelectedProviderSaved() ||
                         (_provider != LLMProviderChoice.Custom && _pendingApiKey.Trim().Length >= 6);
            if (_isValidatingKey)
            {
                _providerPrimaryBtn.Content = "Checking key...";
                _providerPrimaryBtn.IsEnabled = false;
                _providerPrimaryBtn.Opacity = 0.72;
            }
            else if (_allowContinueDespiteKeyProblem)
            {
                _providerPrimaryBtn.Content = "Continue anyway";
                _providerPrimaryBtn.IsEnabled = true;
                _providerPrimaryBtn.Opacity = 1.0;
            }
            else
            {
                _providerPrimaryBtn.Content = ready ? "Continue" : "Skip for now";
                _providerPrimaryBtn.IsEnabled = true;
                _providerPrimaryBtn.Opacity = ready ? 1.0 : 0.78;
            }
        }
    }

    private bool IsSelectedProviderSaved()
    {
        return _provider switch
        {
            LLMProviderChoice.Anthropic => _state.HasAnthropicKey,
            LLMProviderChoice.OpenAI => _state.HasOpenAIKey,
            LLMProviderChoice.OpenRouter => _state.HasOpenRouterKey,
            LLMProviderChoice.Custom =>
                !string.IsNullOrWhiteSpace(_localModel) &&
                CustomOpenAIClient.ResolvedEndpointUrl(_localUrl) is { } uri &&
                CustomOpenAIClient.IsLocalEndpoint(uri),
            _ => false
        };
    }

    private void CommitProviderAndContinue()
    {
        if (_isValidatingKey) return;

        if (_provider is LLMProviderChoice.Anthropic or LLMProviderChoice.OpenAI or LLMProviderChoice.OpenRouter)
        {
            string trimmed = (_providerKeyBox?.Password ?? _pendingApiKey).Trim();
            if (trimmed.Length == 0)
            {
                if (IsSelectedProviderSaved())
                {
                    _state.ProviderChoice = _provider;
                }
                _onRefreshPermissions();
                GoTo(2);
                return;
            }

            if (_allowContinueDespiteKeyProblem)
            {
                if (!SaveProviderKeyAndAdvance(_provider, trimmed))
                    RefreshProviderStepVisuals();
                return;
            }

            StartLiveKeyValidation(_provider, trimmed);
            return;
        }

        _keyError = null;
        if (!string.IsNullOrWhiteSpace(_localUrl)) _state.CustomBaseUrl = _localUrl.Trim();
        if (!string.IsNullOrWhiteSpace(_localModel)) _state.CustomModelId = _localModel.Trim();
        if (IsSelectedProviderSaved()) _state.ProviderChoice = LLMProviderChoice.Custom;
        _onRefreshPermissions();
        GoTo(2);
    }

    private void StartLiveKeyValidation(LLMProviderChoice provider, string trimmedKey)
    {
        CancelKeyValidation();
        int gen = ++_validationGeneration;
        var cts = new CancellationTokenSource();
        _validationCts = cts;
        _isValidatingKey = true;
        _keyError = null;
        _allowContinueDespiteKeyProblem = false;
        RefreshProviderStepVisuals();

        var target = provider switch
        {
            LLMProviderChoice.Anthropic => ApiKeyValidationTarget.Anthropic,
            LLMProviderChoice.OpenAI => ApiKeyValidationTarget.OpenAI,
            LLMProviderChoice.OpenRouter => ApiKeyValidationTarget.OpenRouter,
            _ => ApiKeyValidationTarget.Anthropic
        };

        _ = Task.Run(async () =>
        {
            ApiKeyCheckResult result;
            try
            {
                result = await ApiKeyValidator.ValidateAsync(target, trimmedKey, ct: cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                result = ApiKeyCheckResult.Inconclusive("network error");
            }

            Dispatcher.BeginInvoke(() =>
            {
                if (_closed || gen != _validationGeneration) return;
                _isValidatingKey = false;

                // Never discard a key the user edited while a check was finishing.
                string latestKey = (_providerKeyBox?.Password ?? _pendingApiKey).Trim();
                if (!string.Equals(latestKey, trimmedKey, StringComparison.Ordinal))
                {
                    _allowContinueDespiteKeyProblem = false;
                    _keyError = null;
                    RefreshProviderStepVisuals();
                    return;
                }

                if (result.IsProblem)
                {
                    _allowContinueDespiteKeyProblem = true;
                    _keyError = result.Status == ApiKeyCheckStatus.NoCredits
                        ? "Key accepted, but this account has no credits. Add credits, or click Continue anyway."
                        : "The provider rejected this API key. Check for a typo, or click Continue anyway.";
                    RefreshProviderStepVisuals();
                    return;
                }

                if (!SaveProviderKeyAndAdvance(provider, latestKey))
                {
                    RefreshProviderStepVisuals();
                }
            });
        });
    }

    private bool SaveProviderKeyAndAdvance(LLMProviderChoice provider, string trimmedKey)
    {
        var acct = provider switch
        {
            LLMProviderChoice.Anthropic => SecretAccount.Anthropic,
            LLMProviderChoice.OpenAI => SecretAccount.OpenAI,
            LLMProviderChoice.OpenRouter => SecretAccount.OpenRouter,
            _ => SecretAccount.Anthropic
        };

        if (!_secrets.Save(trimmedKey, acct))
        {
            _keyError = "Could not save API key to Windows Credential Manager.";
            return false;
        }

        _pendingApiKey = string.Empty;
        _allowContinueDespiteKeyProblem = false;
        _keyError = null;
        _state.RefreshSecretStatus();
        _state.ProviderChoice = provider;
        _onRefreshPermissions();
        GoTo(2);
        return true;
    }

    private Wpf.UIElement BuildVoicePackStep()
    {
        var grid = new WpfControls.Grid();
        grid.RowDefinitions.Add(new WpfControls.RowDefinition { Height = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        grid.RowDefinitions.Add(new WpfControls.RowDefinition { Height = Wpf.GridLength.Auto });

        var stack = new WpfControls.StackPanel { Margin = new Wpf.Thickness(0, 12, 0, 0) };
        stack.Children.Add(MakeStepHeader(
            "Voice & microphone",
            "Benson downloads the voice pack in the background so you can start right away."));

        var sileroRow = MakeModelRow(
            "Smart Speech Detection (Silero VAD)",
            "Ignores keyboard clicks and background noise (~2 MB)",
            out _sileroBadge,
            out _);
        sileroRow.Margin = new Wpf.Thickness(0, 14, 0, 0);
        stack.Children.Add(sileroRow);

        if (!_useCloudStt)
        {
            var pkChoice = _state.ParakeetModelChoice;
            var pkRow = MakeModelRow(
                "Parakeet Voice Model",
                $"{pkChoice.ShortName()} ({pkChoice.ApproxDownloadLabel()}, $0, one-time download)",
                out _parakeetBadge,
                out _parakeetDetail);
            pkRow.Margin = new Wpf.Thickness(0, 8, 0, 0);
            stack.Children.Add(pkRow);

            var pkSeg = new WpfControls.Grid();
            var pkOpts = Enum.GetValues<ParakeetModelChoice>();
            for (int i = 0; i < pkOpts.Length; i++)
            {
                pkSeg.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
                var opt = pkOpts[i];
                bool active = pkChoice == opt;
                var b = WpfHelpers.MakeModernButton(
                    content: $"{opt.DisplayName()} · {opt.ApproxDownloadLabel()}",
                    onClick: () =>
                    {
                        _state.ParakeetModelChoice = opt;
                        _downloadFailed = false;
                        _downloadError = null;
                        RenderStep();
                    },
                    cornerRadius: 13,
                    padding: new Wpf.Thickness(0, 3, 0, 3),
                    background: active ? SegmentActiveBrush : WpfHelpers.TransparentBrush,
                    hoverBackground: active ? SegmentActiveBrush : WpfHelpers.HexBrush("#18FFFFFF"),
                    foreground: active ? WpfHelpers.WhiteBrush : WpfHelpers.TextSecondaryBrush,
                    borderBrush: WpfHelpers.TransparentBrush,
                    fontSize: 11);
                b.Height = 26;
                WpfControls.Grid.SetColumn(b, i);
                pkSeg.Children.Add(b);
                _parakeetChoiceBtns.Add(b);
            }
            var pkSegWrap = WpfHelpers.MakeRoundedBorder(pkSeg, cornerRadius: 15, background: SegmentTrackBrush, padding: new Wpf.Thickness(3));
            pkSegWrap.Margin = new Wpf.Thickness(0, 8, 0, 0);
            stack.Children.Add(pkSegWrap);
        }
        else
        {
            var seg = new WpfControls.Grid();
            seg.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
            seg.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
            var cloudOpts = new[] { (STTProviderMode.OpenAI, "OpenAI"), (STTProviderMode.Groq, "Groq") };
            for (int i = 0; i < cloudOpts.Length; i++)
            {
                var (mode, label) = cloudOpts[i];
                bool active = _cloudStt == mode;
                var b = WpfHelpers.MakeModernButton(
                    content: label,
                    onClick: () => { _cloudStt = mode; _downloadError = null; RenderStep(); },
                    cornerRadius: 14,
                    padding: new Wpf.Thickness(0, 4, 0, 4),
                    background: active ? SegmentActiveBrush : WpfHelpers.TransparentBrush,
                    hoverBackground: active ? SegmentActiveBrush : WpfHelpers.HexBrush("#18FFFFFF"),
                    foreground: active ? WpfHelpers.WhiteBrush : WpfHelpers.TextSecondaryBrush,
                    borderBrush: WpfHelpers.TransparentBrush,
                    fontSize: 12);
                b.Height = 28;
                WpfControls.Grid.SetColumn(b, i);
                seg.Children.Add(b);
            }
            var segWrap = WpfHelpers.MakeRoundedBorder(seg, cornerRadius: 16, background: SegmentTrackBrush, padding: new Wpf.Thickness(3));
            segWrap.Margin = new Wpf.Thickness(0, 12, 0, 0);
            stack.Children.Add(segWrap);

            if (_cloudStt == STTProviderMode.Groq && !_state.HasGroqKey)
            {
                stack.Children.Add(new WpfControls.TextBlock
                {
                    Text = "Groq API key",
                    FontSize = 11.5,
                    Foreground = WpfHelpers.TextSecondaryBrush,
                    Margin = new Wpf.Thickness(0, 10, 0, 5)
                });
                var (pbCont, pb, _) = WpfHelpers.MakeDarkPasswordBox("gsk_...", fontSize: 12, height: 34);
                pb.FontFamily = WpfHelpers.MonoFont;
                pb.PasswordChanged += (_, _) =>
                {
                    _pendingGroqKey = pb.Password ?? string.Empty;
                    RefreshVoiceStepVisuals();
                };
                stack.Children.Add(pbCont);
            }
            else if (_cloudStt == STTProviderMode.OpenAI && !_state.HasOpenAIKey)
            {
                stack.Children.Add(new WpfControls.TextBlock
                {
                    Text = "Add an OpenAI API key in step 1 (or in Settings) to use OpenAI cloud voice.",
                    FontSize = 11.5,
                    Foreground = WpfHelpers.AccentAmberBrush,
                    TextWrapping = Wpf.TextWrapping.Wrap,
                    Margin = new Wpf.Thickness(0, 8, 0, 0)
                });
            }
        }

        _voiceModeToggleBtn = WpfHelpers.MakeModernButton(
            content: _useCloudStt
                ? "Use offline Parakeet voice pack instead ($0)"
                : "Use cloud transcription instead (OpenAI / Groq)",
            onClick: () =>
            {
                _useCloudStt = !_useCloudStt;
                _downloadFailed = false;
                _downloadError = null;
                RenderStep();
            },
            cornerRadius: 6,
            padding: new Wpf.Thickness(0, 4, 0, 4),
            background: WpfHelpers.TransparentBrush,
            hoverBackground: WpfHelpers.TransparentBrush,
            foreground: WpfHelpers.TextSecondaryBrush,
            borderBrush: WpfHelpers.TransparentBrush,
            fontSize: 11.5,
            fontWeight: Wpf.FontWeights.Medium);
        _voiceModeToggleBtn.HorizontalAlignment = Wpf.HorizontalAlignment.Left;
        _voiceModeToggleBtn.Margin = new Wpf.Thickness(0, 6, 0, 0);
        stack.Children.Add(_voiceModeToggleBtn);

        // Compact mic check row
        var micGrid = new WpfControls.Grid { Margin = new Wpf.Thickness(0, 10, 0, 0) };
        micGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        micGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = Wpf.GridLength.Auto });
        _micStatusText = new WpfControls.TextBlock
        {
            FontSize = 11.5,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };
        var micBtn = WpfHelpers.MakeModernButton(
            content: "Mic settings",
            onClick: () =>
            {
                try { using var _ = Process.Start(new ProcessStartInfo("ms-settings:privacy-microphone") { UseShellExecute = true }); } catch { }
                _onRefreshPermissions();
            },
            cornerRadius: 12,
            padding: new Wpf.Thickness(9, 4, 9, 4),
            fontSize: 11);
        WpfControls.Grid.SetColumn(_micStatusText, 0);
        WpfControls.Grid.SetColumn(micBtn, 1);
        micGrid.Children.Add(_micStatusText);
        micGrid.Children.Add(micBtn);
        stack.Children.Add(WpfHelpers.MakeRoundedBorder(micGrid, cornerRadius: 11, background: CardBrush, borderBrush: CardBorderBrush, borderThickness: 0.8, padding: new Wpf.Thickness(12, 6, 10, 6)));

        _voiceProgressBar = new WpfControls.ProgressBar
        {
            Height = 5,
            IsIndeterminate = true,
            Foreground = WpfHelpers.AccentBlueBrush,
            Background = WpfHelpers.HexBrush("#22FFFFFF"),
            BorderThickness = new Wpf.Thickness(0),
            Margin = new Wpf.Thickness(0, 10, 0, 0),
            Visibility = Wpf.Visibility.Collapsed
        };
        stack.Children.Add(_voiceProgressBar);

        _downloadErrorText = new WpfControls.TextBlock
        {
            FontSize = 11.5,
            Foreground = WpfHelpers.AccentAmberBrush,
            TextWrapping = Wpf.TextWrapping.Wrap,
            Margin = new Wpf.Thickness(0, 8, 0, 0),
            Visibility = Wpf.Visibility.Collapsed
        };
        stack.Children.Add(_downloadErrorText);

        WpfControls.Grid.SetRow(stack, 0);
        grid.Children.Add(stack);

        var footerStack = new WpfControls.StackPanel();
        _voicePrimaryBtn = MakePrimaryPill("Finish & Download in Background", OnVoicePrimaryClicked, highlighted: true);
        Action? backAction = _initialStep == 0 ? () => GoTo(1) : null;
        footerStack.Children.Add(MakeFooterRow(backAction, _voicePrimaryBtn, out _voiceBackBtn));

        _voiceFallbackBtn = WpfHelpers.MakeModernButton(
            content: "Download now while keeping this window open",
            onClick: () => _ = DownloadVoicePackAsync(),
            cornerRadius: 6,
            padding: new Wpf.Thickness(6, 4, 6, 4),
            background: WpfHelpers.TransparentBrush,
            hoverBackground: WpfHelpers.TransparentBrush,
            foreground: WpfHelpers.TextMutedBrush,
            borderBrush: WpfHelpers.TransparentBrush,
            fontSize: 11.5,
            fontWeight: Wpf.FontWeights.Medium);
        _voiceFallbackBtn.HorizontalAlignment = Wpf.HorizontalAlignment.Center;
        _voiceFallbackBtn.Margin = new Wpf.Thickness(0, 6, 0, 0);
        _voiceFallbackBtn.Visibility = Wpf.Visibility.Collapsed;
        footerStack.Children.Add(_voiceFallbackBtn);

        WpfControls.Grid.SetRow(footerStack, 1);
        grid.Children.Add(footerStack);

        RefreshVoiceStepVisuals();
        return grid;
    }

    private bool IsCloudKeyReady()
    {
        if (!_useCloudStt) return true;
        return _cloudStt == STTProviderMode.OpenAI
            ? _state.HasOpenAIKey
            : (_state.HasGroqKey || _pendingGroqKey.Trim().Length >= 6);
    }

    private bool AreRequiredModelsInstalled() =>
        !AppState.NeedsVoicePack(
            _useCloudStt ? _cloudStt : STTProviderMode.Earlybird,
            _state.IsParakeetInstalled,
            _state.IsSileroVadInstalled);

    private void RefreshVoiceStepVisuals()
    {
        bool busy = _isDownloading || _state.IsSileroVadDownloading || (!_useCloudStt && _state.IsParakeetDownloading);
        bool ready = AreRequiredModelsInstalled();
        bool keyOk = IsCloudKeyReady();

        if (_sileroBadge is not null)
        {
            (_sileroBadge.Text, _sileroBadge.Foreground) = _state.IsSileroVadInstalled
                ? ("\u2713 Ready", WpfHelpers.AccentGreenBrush)
                : (busy ? "Downloading\u2026" : (_downloadFailed ? "Failed" : "Required"),
                   _downloadFailed && !busy ? WpfHelpers.AccentAmberBrush : WpfHelpers.TextSecondaryBrush);
        }

        if (_parakeetBadge is not null)
        {
            (_parakeetBadge.Text, _parakeetBadge.Foreground) = _state.IsParakeetInstalled
                ? ("\u2713 Ready", WpfHelpers.AccentGreenBrush)
                : (busy ? "Downloading\u2026" : (_downloadFailed ? "Failed" : "Required"),
                   _downloadFailed && !busy ? WpfHelpers.AccentAmberBrush : WpfHelpers.TextSecondaryBrush);
        }

        if (_parakeetDetail is not null)
        {
            var pkChoice = _state.ParakeetModelChoice;
            if (_state.IsParakeetInstalled)
                _parakeetDetail.Text = $"{pkChoice.ShortName()} installed ($0 offline).";
            else if (busy && !string.IsNullOrWhiteSpace(_state.ParakeetStatusNote))
                _parakeetDetail.Text = _state.ParakeetStatusNote;
            else
                _parakeetDetail.Text = $"{pkChoice.ShortName()} ({pkChoice.ApproxDownloadLabel()}, $0, one-time download)";
        }

        if (_micStatusText is not null)
        {
            _micStatusText.Text = _state.Permissions.Microphone
                ? "\u2713 Microphone ready (using default Windows input)"
                : "Microphone access needed in Windows Privacy";
            _micStatusText.Foreground = _state.Permissions.Microphone
                ? WpfHelpers.TextSecondaryBrush
                : WpfHelpers.AccentAmberBrush;
        }

        if (_downloadErrorText is not null)
        {
            _downloadErrorText.Text = _downloadError ?? string.Empty;
            _downloadErrorText.Visibility = string.IsNullOrWhiteSpace(_downloadError)
                ? Wpf.Visibility.Collapsed
                : Wpf.Visibility.Visible;
        }

        if (_voiceProgressBar is not null)
        {
            _voiceProgressBar.Visibility = busy ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        }

        if (_voicePrimaryBtn is not null)
        {
            _voicePrimaryBtn.Content = ready
                ? "Finish Setup"
                : busy
                    ? "Finish (Continue in Background)"
                    : "Finish & Download in Background";
            _voicePrimaryBtn.IsEnabled = keyOk;
            _voicePrimaryBtn.Background = keyOk ? PrimaryBgBrush : MutedBgBrush;
            _voicePrimaryBtn.Foreground = keyOk ? PrimaryFgBrush : MutedFgBrush;
        }

        if (_voiceBackBtn is not null) _voiceBackBtn.IsEnabled = !busy;
        if (_voiceModeToggleBtn is not null) _voiceModeToggleBtn.IsEnabled = !busy;
        foreach (var b in _parakeetChoiceBtns) b.IsEnabled = !busy;
        if (_voiceFallbackBtn is not null)
        {
            _voiceFallbackBtn.Visibility = !ready && !busy && keyOk
                ? Wpf.Visibility.Visible
                : Wpf.Visibility.Collapsed;
        }
    }

    private void OnVoicePrimaryClicked()
    {
        if (!SaveVoicePreferencesAndMarkCompleted())
        {
            return;
        }

        if (!AreRequiredModelsInstalled())
        {
            BackgroundVoiceDownloadRequested = true;
            if (_onStartBackgroundVoiceDownload is not null)
            {
                _onStartBackgroundVoiceDownload();
            }
            else if (!_isDownloading)
            {
                _ = StartVoicePackDownloadFireAndForgetAsync();
            }
        }

        GoTo(3);
    }

    private bool SaveVoicePreferencesAndMarkCompleted()
    {
        if (_useCloudStt && _cloudStt == STTProviderMode.Groq && !_state.HasGroqKey)
        {
            string trimmed = _pendingGroqKey.Trim();
            if (trimmed.Length > 0)
            {
                if (!_secrets.Save(trimmed, SecretAccount.Groq))
                {
                    _downloadError = "Could not save Groq API key to Windows Credential Manager.";
                    RefreshVoiceStepVisuals();
                    return false;
                }
                _pendingGroqKey = string.Empty;
                _state.RefreshSecretStatus();
            }
        }

        _state.UseSileroVad = true;
        _state.SttMode = _useCloudStt
            ? _cloudStt
            : (EarlybirdLocalStt.IsAvailableOnDisk() ? STTProviderMode.Earlybird : STTProviderMode.Parakeet);
        _state.HasCompletedOnboarding = true;
        return true;
    }

    private async Task StartVoicePackDownloadFireAndForgetAsync()
    {
        try
        {
            var tasks = new List<Task>(2);
            if (!_state.IsSileroVadInstalled) tasks.Add(_onDownloadSileroVad());
            if (!_useCloudStt && !_state.IsParakeetInstalled) tasks.Add(_onDownloadParakeet());
            if (tasks.Count > 0) await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            // Status note in Settings surfaces any background download error.
        }
    }

    private async Task DownloadVoicePackAsync()
    {
        if (_isDownloading) return;
        if (_useCloudStt && _cloudStt == STTProviderMode.Groq && !_state.HasGroqKey)
        {
            string trimmed = _pendingGroqKey.Trim();
            if (!_secrets.Save(trimmed, SecretAccount.Groq))
            {
                _downloadError = "Could not save Groq API key to Windows Credential Manager.";
                RefreshVoiceStepVisuals();
                return;
            }
            _pendingGroqKey = string.Empty;
            _state.RefreshSecretStatus();
        }

        _isDownloading = true;
        _downloadFailed = false;
        _downloadError = null;
        _state.UseSileroVad = true;
        _state.SttMode = _useCloudStt
            ? _cloudStt
            : (EarlybirdLocalStt.IsAvailableOnDisk() ? STTProviderMode.Earlybird : STTProviderMode.Parakeet);
        RefreshVoiceStepVisuals();

        try
        {
            var tasks = new List<Task>(2);
            if (!_state.IsSileroVadInstalled) tasks.Add(_onDownloadSileroVad());
            if (!_useCloudStt && !_state.IsParakeetInstalled) tasks.Add(_onDownloadParakeet());
            if (tasks.Count > 0) await Task.WhenAll(tasks);
        }
        catch (Exception ex)
        {
            _downloadError = ex.Message;
        }
        finally
        {
            _isDownloading = false;
        }

        if (_closed) return;
        if (AreRequiredModelsInstalled())
        {
            _downloadFailed = false;
            _downloadError = null;
            CompleteVoiceSetup(fallbackOffline: false);
        }
        else
        {
            _downloadFailed = true;
            if (string.IsNullOrWhiteSpace(_downloadError))
            {
                _downloadError = !string.IsNullOrWhiteSpace(_state.ParakeetStatusNote) && !_useCloudStt
                    ? _state.ParakeetStatusNote
                    : "Download did not finish. Check your connection and try again.";
            }
            RefreshVoiceStepVisuals();
        }
    }

    private void CompleteVoiceSetup(bool fallbackOffline)
    {
        if (_useCloudStt && _cloudStt == STTProviderMode.Groq && !_state.HasGroqKey)
        {
            string trimmed = _pendingGroqKey.Trim();
            if (trimmed.Length > 0)
            {
                if (!_secrets.Save(trimmed, SecretAccount.Groq))
                {
                    _downloadError = "Could not save Groq API key to Windows Credential Manager.";
                    RefreshVoiceStepVisuals();
                    return;
                }
                _pendingGroqKey = string.Empty;
                _state.RefreshSecretStatus();
            }
        }
        _state.UseSileroVad = true;
        _state.SttMode = _useCloudStt
            ? _cloudStt
            : (EarlybirdLocalStt.IsAvailableOnDisk() ? STTProviderMode.Earlybird : STTProviderMode.Parakeet);
        _state.HasCompletedOnboarding = true;
        if (fallbackOffline) Close();
        else GoTo(3);
    }

    private Wpf.UIElement BuildDoneStep()
    {
        var grid = new WpfControls.Grid();
        grid.RowDefinitions.Add(new WpfControls.RowDefinition { Height = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        grid.RowDefinitions.Add(new WpfControls.RowDefinition { Height = Wpf.GridLength.Auto });

        var center = new WpfControls.StackPanel
        {
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            HorizontalAlignment = Wpf.HorizontalAlignment.Stretch
        };
        var orb = BuildOrb(complete: true);
        orb.HorizontalAlignment = Wpf.HorizontalAlignment.Center;
        orb.Margin = new Wpf.Thickness(0, 0, 0, 20);
        center.Children.Add(orb);
        center.Children.Add(new WpfControls.TextBlock
        {
            Text = "You're all set",
            FontFamily = WpfHelpers.DisplayFont,
            FontSize = 25,
            FontWeight = Wpf.FontWeights.SemiBold,
            HorizontalAlignment = Wpf.HorizontalAlignment.Center
        });
        center.Children.Add(new WpfControls.TextBlock
        {
            Text = "Benson lives in your system tray.\nTry either of these anytime:",
            FontSize = 13,
            Foreground = WpfHelpers.TextSecondaryBrush,
            TextAlignment = Wpf.TextAlignment.Center,
            LineHeight = 19,
            Margin = new Wpf.Thickness(0, 8, 0, 20)
        });
        var tip1 = MakeTipCard("\"Benson, open YouTube\"", "Say it once, then keep talking naturally");
        var tip2 = MakeTipCard(_state.CommandBarHotkey.DisplayName(), "Type silently from the command bar anytime");
        tip2.Margin = new Wpf.Thickness(0, 10, 0, 0);
        center.Children.Add(tip1);
        center.Children.Add(tip2);
        if (BackgroundVoiceDownloadRequested || _state.IsParakeetDownloading || _state.IsSileroVadDownloading)
        {
            var dlStack = new WpfControls.StackPanel { Orientation = WpfControls.Orientation.Vertical };
            dlStack.Children.Add(new WpfControls.TextBlock
            {
                Text = "Downloading voice pack in the background...",
                FontSize = 11.5,
                Foreground = WpfHelpers.TextSecondaryBrush
            });
            dlStack.Children.Add(new WpfControls.ProgressBar
            {
                Height = 4,
                IsIndeterminate = true,
                Foreground = WpfHelpers.AccentBlueBrush,
                Background = WpfHelpers.HexBrush("#22FFFFFF"),
                BorderThickness = new Wpf.Thickness(0),
                Margin = new Wpf.Thickness(0, 6, 0, 0)
            });
            var dlCard = WpfHelpers.MakeRoundedBorder(
                dlStack,
                cornerRadius: 10,
                background: CardBrush,
                borderBrush: CardBorderBrush,
                borderThickness: 0.8,
                padding: new Wpf.Thickness(12, 8, 12, 8));
            dlCard.Margin = new Wpf.Thickness(0, 10, 0, 0);
            center.Children.Add(dlCard);
        }
        WpfControls.Grid.SetRow(center, 0);
        grid.Children.Add(center);

        var doneBtn = MakePrimaryPill("Start Using Benson", Close, highlighted: true);
        WpfControls.Grid.SetRow(doneBtn, 1);
        grid.Children.Add(doneBtn);
        return grid;
    }

    private static WpfControls.Grid BuildOrb(bool complete)
    {
        var box = new WpfControls.Grid { Width = 72, Height = 72 };
        var grad = new WpfMedia.RadialGradientBrush
        {
            GradientOrigin = new Wpf.Point(0.32, 0.28),
            Center = new Wpf.Point(0.45, 0.45),
            RadiusX = 0.65,
            RadiusY = 0.65
        };
        grad.GradientStops.Add(new WpfMedia.GradientStop(WpfHelpers.HexColor("#FFD6F0FF"), 0.0));
        grad.GradientStops.Add(new WpfMedia.GradientStop(WpfHelpers.HexColor("#FF57B8FF"), 0.42));
        grad.GradientStops.Add(new WpfMedia.GradientStop(WpfHelpers.HexColor("#FF247DF5"), 1.0));
        grad.Freeze();

        var circle = new WpfShapes.Ellipse
        {
            Width = 64,
            Height = 64,
            Fill = grad,
            Effect = WpfHelpers.MakeShadow(blurRadius: 20, shadowDepth: 4, opacity: 0.40, color: WpfHelpers.HexColor("#FF247DF5"))
        };
        box.Children.Add(circle);
        box.Children.Add(new WpfControls.TextBlock
        {
            Text = complete ? "\u2713" : "\u27A4",
            FontSize = complete ? 24 : 20,
            FontWeight = Wpf.FontWeights.SemiBold,
            Foreground = WpfHelpers.WhiteBrush,
            HorizontalAlignment = Wpf.HorizontalAlignment.Center,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        });
        return box;
    }

    private static WpfControls.StackPanel MakeStepHeader(string title, string subtitle)
    {
        var sp = new WpfControls.StackPanel();
        sp.Children.Add(new WpfControls.TextBlock
        {
            Text = title,
            FontFamily = WpfHelpers.DisplayFont,
            FontSize = 22,
            FontWeight = Wpf.FontWeights.SemiBold
        });
        sp.Children.Add(new WpfControls.TextBlock
        {
            Text = subtitle,
            FontSize = 13,
            Foreground = WpfHelpers.TextSecondaryBrush,
            TextWrapping = Wpf.TextWrapping.Wrap,
            Margin = new Wpf.Thickness(0, 5, 0, 0)
        });
        return sp;
    }

    private static WpfControls.Border MakeModelRow(string title, string detail, out WpfControls.TextBlock badge, out WpfControls.TextBlock detailBlock)
    {
        var g = new WpfControls.Grid();
        g.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        g.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = Wpf.GridLength.Auto });

        var left = new WpfControls.StackPanel();
        left.Children.Add(new WpfControls.TextBlock { Text = title, FontSize = 13, FontWeight = Wpf.FontWeights.SemiBold });
        detailBlock = new WpfControls.TextBlock
        {
            Text = detail,
            FontSize = 11.5,
            Foreground = WpfHelpers.TextSecondaryBrush,
            TextWrapping = Wpf.TextWrapping.Wrap,
            Margin = new Wpf.Thickness(0, 2, 10, 0)
        };
        left.Children.Add(detailBlock);

        badge = new WpfControls.TextBlock
        {
            Text = "Required",
            FontSize = 11,
            FontWeight = Wpf.FontWeights.Medium,
            Foreground = WpfHelpers.TextSecondaryBrush,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };

        WpfControls.Grid.SetColumn(left, 0);
        WpfControls.Grid.SetColumn(badge, 1);
        g.Children.Add(left);
        g.Children.Add(badge);

        return WpfHelpers.MakeRoundedBorder(g, cornerRadius: 12, background: CardBrush, borderBrush: CardBorderBrush, borderThickness: 0.85, padding: new Wpf.Thickness(14, 11, 14, 11));
    }

    private static WpfControls.Border MakeTipCard(string headline, string detail)
    {
        var sp = new WpfControls.StackPanel();
        sp.Children.Add(new WpfControls.TextBlock { Text = headline, FontSize = 13, FontWeight = Wpf.FontWeights.SemiBold });
        sp.Children.Add(new WpfControls.TextBlock { Text = detail, FontSize = 11.5, Foreground = WpfHelpers.TextSecondaryBrush, Margin = new Wpf.Thickness(0, 2, 0, 0) });
        return WpfHelpers.MakeRoundedBorder(sp, cornerRadius: 12, background: CardBrush, borderBrush: CardBorderBrush, borderThickness: 0.85, padding: new Wpf.Thickness(14, 10, 14, 10));
    }

    private static WpfControls.Button MakePrimaryPill(string text, Action onClick, bool highlighted)
    {
        var btn = WpfHelpers.MakeModernButton(
            content: text,
            onClick: onClick,
            cornerRadius: 20,
            padding: new Wpf.Thickness(16, 8, 16, 8),
            background: highlighted ? PrimaryBgBrush : MutedBgBrush,
            hoverBackground: highlighted ? PrimaryHoverBrush : WpfHelpers.HexBrush("#30FFFFFF"),
            foreground: highlighted ? PrimaryFgBrush : MutedFgBrush,
            borderBrush: WpfHelpers.TransparentBrush,
            fontSize: 13,
            fontWeight: Wpf.FontWeights.SemiBold);
        btn.Height = 40;
        btn.HorizontalAlignment = Wpf.HorizontalAlignment.Stretch;
        return btn;
    }

    private static WpfControls.Grid MakeFooterRow(Action? onBack, WpfControls.Button primaryBtn, out WpfControls.Button? backBtn)
    {
        var g = new WpfControls.Grid();
        backBtn = null;
        if (onBack is not null)
        {
            g.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(86) });
            g.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(10) });
            g.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });

            backBtn = WpfHelpers.MakeModernButton(
                content: "Back",
                onClick: onBack,
                cornerRadius: 20,
                padding: new Wpf.Thickness(0),
                background: WpfHelpers.HexBrush("#14FFFFFF"),
                hoverBackground: WpfHelpers.HexBrush("#22FFFFFF"),
                foreground: WpfHelpers.TextSecondaryBrush,
                borderBrush: CardBorderBrush,
                fontSize: 12.5,
                fontWeight: Wpf.FontWeights.Medium);
            backBtn.Height = 40;
            WpfControls.Grid.SetColumn(backBtn, 0);
            WpfControls.Grid.SetColumn(primaryBtn, 2);
            g.Children.Add(backBtn);
            g.Children.Add(primaryBtn);
        }
        else
        {
            g.Children.Add(primaryBtn);
        }
        return g;
    }
}
