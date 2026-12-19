using System.Diagnostics;
using System.Globalization;
using System.IO;
using Benson.Core.Models;
using Benson.Core.Networking;
using Benson.Core.State;
using Wpf = System.Windows;
using WpfControls = System.Windows.Controls;
using WpfImaging = System.Windows.Media.Imaging;
using WpfInput = System.Windows.Input;
using WpfMedia = System.Windows.Media;

namespace Benson.Windows.UI;

/// <summary>
/// Draggable non-activating floating dark card for displaying OpenRouter-generated images on screen
/// with 1-click Copy, Save to Desktop, and Close actions. Releases decoded image memory immediately on dismiss.
/// </summary>
internal sealed class GeneratedImageWindow : IDisposable
{
    private const double CardWidth = 384.0;
    private const double ShadowPad = 20.0;

    private readonly AppState _appState;
    private readonly Wpf.Window _window;
    private readonly WpfControls.Image _imageView;
    private readonly WpfControls.TextBlock _promptText;
    private readonly WpfControls.TextBlock _metaText;
    private readonly WpfControls.Button _copyBtn;
    private readonly WpfControls.Button _saveBtn;

    private GeneratedImageArtifact? _currentArtifact;
    private WpfImaging.BitmapImage? _currentBitmap;
    private string? _savedPath;
    private bool _disposed;

    public GeneratedImageWindow(AppState appState)
    {
        _appState = appState;

        _imageView = new WpfControls.Image
        {
            Stretch = WpfMedia.Stretch.Uniform,
            MaxWidth = CardWidth - 20,
            MaxHeight = 340,
            HorizontalAlignment = Wpf.HorizontalAlignment.Center
        };

        var imageClipBorder = new WpfControls.Border
        {
            CornerRadius = new Wpf.CornerRadius(11),
            ClipToBounds = true,
            Background = WpfHelpers.HexBrush("#FF0B0C10"),
            Child = _imageView
        };

        var closeBtn = WpfHelpers.MakeModernButton(
            content: "\u2715",
            onClick: () => _appState.DismissGeneratedImage(),
            cornerRadius: 12,
            padding: new Wpf.Thickness(0),
            background: WpfHelpers.HexBrush("#A8000000"),
            hoverBackground: WpfHelpers.HexBrush("#D8000000"),
            pressedBackground: WpfHelpers.HexBrush("#FF1F232B"),
            foreground: WpfHelpers.WhiteBrush,
            borderBrush: WpfHelpers.HexBrush("#33FFFFFF"),
            borderThickness: 0.75,
            fontSize: 10.5,
            fontWeight: Wpf.FontWeights.Bold,
            toolTip: "Close image preview");
        closeBtn.Width = 24;
        closeBtn.Height = 24;
        closeBtn.HorizontalAlignment = Wpf.HorizontalAlignment.Right;
        closeBtn.VerticalAlignment = Wpf.VerticalAlignment.Top;
        closeBtn.Margin = new Wpf.Thickness(0, 7, 7, 0);

        var imageStage = new WpfControls.Grid();
        imageStage.Children.Add(imageClipBorder);
        imageStage.Children.Add(closeBtn);

        _promptText = new WpfControls.TextBlock
        {
            FontFamily = WpfHelpers.UiFont,
            FontSize = 11.5,
            FontWeight = Wpf.FontWeights.Medium,
            Foreground = WpfHelpers.TextPrimaryBrush,
            TextTrimming = Wpf.TextTrimming.CharacterEllipsis
        };

        _metaText = new WpfControls.TextBlock
        {
            FontFamily = WpfHelpers.MonoFont,
            FontSize = 10.0,
            Foreground = WpfHelpers.TextMutedBrush,
            TextTrimming = Wpf.TextTrimming.CharacterEllipsis
        };

        var labelStack = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Vertical,
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Margin = new Wpf.Thickness(2, 0, 8, 0)
        };
        labelStack.Children.Add(_promptText);
        labelStack.Children.Add(_metaText);

        _copyBtn = WpfHelpers.MakeModernButton(
            content: "Copy",
            onClick: CopyCurrentImage,
            cornerRadius: 7,
            padding: new Wpf.Thickness(10, 4, 10, 4),
            background: WpfHelpers.HexBrush("#22FFFFFF"),
            hoverBackground: WpfHelpers.HexBrush("#36FFFFFF"),
            pressedBackground: WpfHelpers.HexBrush("#46FFFFFF"),
            foreground: WpfHelpers.WhiteBrush,
            borderBrush: WpfHelpers.TransparentBrush,
            borderThickness: 0,
            fontSize: 11.0,
            fontWeight: Wpf.FontWeights.SemiBold,
            toolTip: "Copy image to clipboard");

        _saveBtn = WpfHelpers.MakeModernButton(
            content: "Save",
            onClick: SaveOrRevealCurrentImage,
            cornerRadius: 7,
            padding: new Wpf.Thickness(10, 4, 10, 4),
            background: WpfHelpers.HexBrush("#22FFFFFF"),
            hoverBackground: WpfHelpers.HexBrush("#36FFFFFF"),
            pressedBackground: WpfHelpers.HexBrush("#46FFFFFF"),
            foreground: WpfHelpers.WhiteBrush,
            borderBrush: WpfHelpers.TransparentBrush,
            borderThickness: 0,
            fontSize: 11.0,
            fontWeight: Wpf.FontWeights.SemiBold,
            toolTip: "Save image to Desktop");
        _saveBtn.Margin = new Wpf.Thickness(6, 0, 0, 0);

        var footer = new WpfControls.Grid
        {
            Margin = new Wpf.Thickness(2, 10, 2, 0)
        };
        footer.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = Wpf.GridLength.Auto });
        footer.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = Wpf.GridLength.Auto });
        WpfControls.Grid.SetColumn(labelStack, 0);
        WpfControls.Grid.SetColumn(_copyBtn, 1);
        WpfControls.Grid.SetColumn(_saveBtn, 2);
        footer.Children.Add(labelStack);
        footer.Children.Add(_copyBtn);
        footer.Children.Add(_saveBtn);

        var cardStack = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Vertical
        };
        cardStack.Children.Add(imageStage);
        cardStack.Children.Add(footer);

        var card = WpfHelpers.MakeRoundedBorder(
            child: cardStack,
            cornerRadius: 16,
            background: WpfHelpers.HexBrush("#F5111216"),
            borderBrush: WpfHelpers.HexBrush("#26FFFFFF"),
            borderThickness: 0.9,
            padding: new Wpf.Thickness(10));
        card.Width = CardWidth;
        card.Effect = WpfHelpers.MakeShadow(blurRadius: 22, shadowDepth: 7, opacity: 0.55, color: WpfMedia.Colors.Black);

        var outer = new WpfControls.Border
        {
            Padding = new Wpf.Thickness(ShadowPad),
            Background = WpfHelpers.TransparentBrush,
            Child = card
        };

        _window = new Wpf.Window
        {
            Title = "Benson Generated Image",
            SizeToContent = Wpf.SizeToContent.WidthAndHeight,
            AllowsTransparency = true,
            WindowStyle = Wpf.WindowStyle.None,
            Background = WpfHelpers.TransparentBrush,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = Wpf.ResizeMode.NoResize,
            Focusable = false,
            Content = outer
        };

        card.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == WpfInput.MouseButtonState.Pressed)
            {
                try { _window.DragMove(); } catch { }
            }
        };

        WpfHelpers.ApplyOverlayWindowStyles(_window, clickThrough: false, noActivate: true);
        WpfHelpers.SetStealthExcludeFromCapture(_window, _appState.StealthOnScreenShare);
        WpfHelpers.EnsureWindowHandle(_window);
    }

    public void SetStealth(bool stealth)
    {
        if (_disposed) return;
        WpfHelpers.SetStealthExcludeFromCapture(_window, stealth);
    }

    public void Sync(GeneratedImageArtifact? artifact)
    {
        if (_disposed) return;
        if (artifact is null)
        {
            HideAndRelease();
            return;
        }
        if (_currentArtifact?.Id == artifact.Id && _window.IsVisible)
            return;

        WpfImaging.BitmapImage? bitmap = DecodeBitmap(artifact.ImageData);
        if (bitmap is null)
        {
            HideAndRelease();
            return;
        }

        _currentArtifact = artifact;
        _currentBitmap = bitmap;
        _savedPath = null;
        _imageView.Source = bitmap;
        _promptText.Text = artifact.Prompt;
        _promptText.ToolTip = $"{artifact.Prompt}\nModel: {artifact.ModelId}";
        _metaText.Text = artifact.EstimatedCostUsd is { } cost && cost > 0
            ? $"{artifact.ModelId} \u00B7 {OpenRouterCatalog.Pricing.FormatUsd(cost)}"
            : artifact.ModelId;
        _copyBtn.Content = "Copy";
        _saveBtn.Content = "Save";
        _saveBtn.ToolTip = "Save image to Desktop";

        _window.UpdateLayout();
        PositionTopRight();
        WpfHelpers.SetStealthExcludeFromCapture(_window, _appState.StealthOnScreenShare);
        if (!_window.IsVisible)
            _window.Show();
    }

    private void PositionTopRight()
    {
        var screens = WpfHelpers.GetAllScreensInfo();
        var primary = screens.FirstOrDefault(s => s.IsPrimary);
        if (primary.DipWorkArea.Width <= 0 && screens.Count > 0)
            primary = screens[0];

        double w = _window.ActualWidth > 0 ? _window.ActualWidth : (CardWidth + ShadowPad * 2);
        if (primary.DipWorkArea.Width > 0)
        {
            _window.Left = Math.Max(primary.DipWorkArea.Left + 8, primary.DipWorkArea.Right - w - 12);
            _window.Top = primary.DipWorkArea.Top + 44;
        }
        else
        {
            _window.Left = 80;
            _window.Top = 60;
        }
    }

    private void CopyCurrentImage()
    {
        if (_currentBitmap is null) return;
        try
        {
            Wpf.Clipboard.SetImage(_currentBitmap);
            _copyBtn.Content = "Copied";
            var id = _currentArtifact?.Id;
            _ = Task.Delay(1600).ContinueWith(static (t, state) =>
            {
                var (win, expectedId) = ((GeneratedImageWindow, Guid?))state!;
                win._window.Dispatcher.BeginInvoke(() =>
                {
                    if (!win._disposed && win._currentArtifact?.Id == expectedId)
                        win._copyBtn.Content = "Copy";
                });
            }, (this, id));
        }
        catch (Exception ex)
        {
            _appState.AppendLog($"Could not copy generated image: {ex.Message}");
        }
    }

    private void SaveOrRevealCurrentImage()
    {
        if (_currentArtifact is null) return;
        if (!string.IsNullOrEmpty(_savedPath) && File.Exists(_savedPath))
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_savedPath}\"") { UseShellExecute = true });
            }
            catch { }
            return;
        }

        try
        {
            string desktop = BensonPaths.DesktopDirectory;
            Directory.CreateDirectory(desktop);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string ext = _currentArtifact.FileExtension;
            string path = Path.Combine(desktop, $"Benson-Image-{stamp}.{ext}");
            int suffix = 2;
            while (File.Exists(path) && suffix < 100)
            {
                path = Path.Combine(desktop, $"Benson-Image-{stamp}-{suffix}.{ext}");
                suffix++;
            }
            File.WriteAllBytes(path, _currentArtifact.ImageData);
            _savedPath = path;
            _saveBtn.Content = "Reveal";
            _saveBtn.ToolTip = $"Show {Path.GetFileName(path)} in Explorer";
            _appState.AppendLog($"Saved generated image to {Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            _appState.AppendLog($"Failed to save generated image: {ex.Message}");
        }
    }

    private void HideAndRelease()
    {
        if (_window.IsVisible)
            _window.Hide();
        _imageView.Source = null;
        _currentBitmap = null;
        _currentArtifact = null;
        _savedPath = null;
    }

    private static WpfImaging.BitmapImage? DecodeBitmap(byte[] data)
    {
        if (data is null || data.Length == 0) return null;
        try
        {
            using var ms = new MemoryStream(data, writable: false);
            var bmp = new WpfImaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = WpfImaging.BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            if (bmp.CanFreeze) bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        HideAndRelease();
        try { _window.Close(); } catch { }
    }
}
