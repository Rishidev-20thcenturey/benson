using System.Collections.ObjectModel;
using System.ComponentModel;
using Benson.Core.Networking;
using Wpf = System.Windows;
using WpfControls = System.Windows.Controls;
using WpfData = System.Windows.Data;
using WpfInput = System.Windows.Input;

namespace Benson.Windows.UI;

/// <summary>
/// Searchable, virtualized OpenRouter model picker matching the dark Benson Settings UI.
/// Displays subtle right-aligned pricing next to each model, from
/// <see cref="OpenRouterCatalog.FetchCatalogAsync(CancellationToken)"/>.
/// </summary>
internal sealed class OpenRouterModelPickerControl : WpfControls.UserControl, IDisposable
{
    private sealed class ModelRowItem : INotifyPropertyChanged
    {
        private bool _isSelected;

        public ModelRowItem(string id, string name, string? priceLabel, string? tooltip, bool isSelected)
        {
            Id = id;
            Name = name;
            PriceLabel = priceLabel ?? string.Empty;
            Tooltip = string.IsNullOrWhiteSpace(tooltip) ? id : tooltip;
            _isSelected = isSelected;
        }

        public string Id { get; }
        public string Name { get; }
        public string PriceLabel { get; }
        public string Tooltip { get; }
        public Wpf.Visibility PriceVisibility => string.IsNullOrEmpty(PriceLabel) ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CheckVisibility)));
            }
        }

        public Wpf.Visibility CheckVisibility => _isSelected ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly ObservableCollection<ModelRowItem> _visibleRows = [];
    private readonly WpfControls.TextBlock _selectedIdText;
    private readonly WpfControls.Button _refreshButton;
    private readonly WpfControls.Border _warningBanner;
    private readonly WpfControls.TextBlock _warningText;
    private readonly WpfControls.TextBox _searchBox;
    private readonly WpfControls.ListBox _listBox;
    private readonly WpfControls.TextBlock _captionText;

    private IReadOnlyList<OpenRouterCatalog.Model> _allModels = [];
    private string _selectedModelId = OpenRouterCatalog.DefaultModel;
    private bool _hasAttemptedLoad;
    private bool _isLoading;
    private string? _fetchError;
    private bool _suppressListSelection;
    private int _fetchGeneration;
    private CancellationTokenSource? _fetchCts;
    private bool _disposed;

    public event Action<string>? SelectionChanged;

    public OpenRouterModelPickerControl()
    {
        var root = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Vertical
        };

        // Header: "Model" label + selected model ID + refresh button
        var header = new WpfControls.Grid
        {
            Margin = new Wpf.Thickness(0, 0, 0, 5)
        };
        header.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = Wpf.GridLength.Auto });
        header.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        header.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = Wpf.GridLength.Auto });

        var modelLabel = new WpfControls.TextBlock
        {
            Text = "Model",
            FontFamily = WpfHelpers.UiFont,
            FontSize = 11.5,
            FontWeight = Wpf.FontWeights.Medium,
            Foreground = WpfHelpers.TextSecondaryBrush,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };
        WpfControls.Grid.SetColumn(modelLabel, 0);
        header.Children.Add(modelLabel);

        _selectedIdText = new WpfControls.TextBlock
        {
            Text = _selectedModelId,
            FontFamily = WpfHelpers.MonoFont,
            FontSize = 10.5,
            Foreground = WpfHelpers.TextPrimaryBrush,
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            HorizontalAlignment = Wpf.HorizontalAlignment.Right,
            TextTrimming = Wpf.TextTrimming.CharacterEllipsis,
            Margin = new Wpf.Thickness(8, 0, 6, 0),
            ToolTip = _selectedModelId
        };
        WpfControls.Grid.SetColumn(_selectedIdText, 1);
        header.Children.Add(_selectedIdText);

        _refreshButton = WpfHelpers.MakeModernButton(
            content: "\u21BB",
            onClick: RefreshCatalog,
            cornerRadius: 6,
            padding: new Wpf.Thickness(7, 2, 7, 2),
            background: WpfHelpers.HexBrush("#16FFFFFF"),
            hoverBackground: WpfHelpers.HexBrush("#28FFFFFF"),
            pressedBackground: WpfHelpers.HexBrush("#36FFFFFF"),
            foreground: WpfHelpers.TextPrimaryBrush,
            borderBrush: WpfHelpers.BorderSubtleBrush,
            borderThickness: 0.75,
            fontSize: 12,
            fontWeight: Wpf.FontWeights.Normal,
            toolTip: "Refresh OpenRouter model catalog");
        _refreshButton.MinWidth = 26;
        _refreshButton.Height = 23;
        WpfControls.Grid.SetColumn(_refreshButton, 2);
        header.Children.Add(_refreshButton);
        root.Children.Add(header);

        // Amber warning banner (fetch failure or selected model missing from catalog)
        _warningText = new WpfControls.TextBlock
        {
            FontFamily = WpfHelpers.UiFont,
            FontSize = 10.5,
            Foreground = WpfHelpers.AccentAmberBrush,
            TextWrapping = Wpf.TextWrapping.Wrap
        };
        _warningBanner = WpfHelpers.MakeRoundedBorder(
            child: _warningText,
            cornerRadius: 7,
            background: WpfHelpers.HexBrush("#24FFB340"),
            borderBrush: WpfHelpers.HexBrush("#66FFB340"),
            borderThickness: 0.75,
            padding: new Wpf.Thickness(8, 5, 8, 5));
        _warningBanner.Margin = new Wpf.Thickness(0, 0, 0, 6);
        _warningBanner.Visibility = Wpf.Visibility.Collapsed;
        root.Children.Add(_warningBanner);

        // Search input
        var (searchContainer, searchBox, _) = WpfHelpers.MakeDarkTextBox(
            placeholder: "Search by name or model ID",
            initialText: string.Empty,
            fontSize: 11.5,
            height: 27);
        _searchBox = searchBox;
        _searchBox.TextChanged += (_, _) => RebuildFilteredRows();
        searchContainer.Margin = new Wpf.Thickness(0, 0, 0, 6);
        root.Children.Add(searchContainer);

        // Scrollable virtualized ListBox
        _listBox = CreateModelListBox(_visibleRows, 136);
        _listBox.SelectionChanged += OnListBoxSelectionChanged;

        var listFrame = WpfHelpers.MakeRoundedBorder(
            child: _listBox,
            cornerRadius: 8,
            background: WpfHelpers.SurfaceInputBrush,
            borderBrush: WpfHelpers.BorderSubtleBrush,
            borderThickness: 0.85,
            padding: new Wpf.Thickness(0));
        root.Children.Add(listFrame);

        // Caption below list
        _captionText = new WpfControls.TextBlock
        {
            Text = "Loading OpenRouter models...",
            FontFamily = WpfHelpers.UiFont,
            FontSize = 10,
            Foreground = WpfHelpers.TextMutedBrush,
            Margin = new Wpf.Thickness(2, 5, 2, 0),
            TextWrapping = Wpf.TextWrapping.Wrap
        };
        root.Children.Add(_captionText);


        Content = root;
    }

    public string SelectedModelId
    {
        get => _selectedModelId;
        set
        {
            string normalized = string.IsNullOrWhiteSpace(value)
                ? OpenRouterCatalog.DefaultModel
                : value.Trim();
            if (string.Equals(_selectedModelId, normalized, StringComparison.Ordinal))
            {
                return;
            }
            _selectedModelId = normalized;
            _selectedIdText.Text = normalized;
            _selectedIdText.ToolTip = normalized;
            UpdateRowSelectionVisuals();
            UpdateWarningBanner();
        }
    }

    public void EnsureLoaded()
    {
        if (_disposed || _hasAttemptedLoad || _isLoading) return;
        RefreshCatalog();
    }

    public void RefreshCatalog()
    {
        if (_disposed) return;

        _hasAttemptedLoad = true;
        _isLoading = true;
        _fetchError = null;
        int gen = ++_fetchGeneration;

        try { _fetchCts?.Cancel(); } catch { }
        try { _fetchCts?.Dispose(); } catch { }
        _fetchCts = new CancellationTokenSource();
        var ct = _fetchCts.Token;

        UpdateLoadingUi();
        UpdateWarningBanner();
        UpdateCaption();

        _ = Task.Run(async () =>
        {
            try
            {
                var catalog = await OpenRouterCatalog.FetchCatalogAsync(ct).ConfigureAwait(false);
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (_disposed || gen != _fetchGeneration) return;
                    _allModels = catalog.ChatModels;
                    _isLoading = false;
                    _fetchError = null;
                    UpdateLoadingUi();
                    RebuildFilteredRows();
                    UpdateWarningBanner();
                    UpdateCaption();
                });
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer refresh or disposal.
            }
            catch (Exception ex)
            {
                string detail = string.IsNullOrWhiteSpace(ex.Message)
                    ? "Could not reach OpenRouter."
                    : ex.Message;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (_disposed || gen != _fetchGeneration) return;
                    _isLoading = false;
                    _fetchError = detail;
                    UpdateLoadingUi();
                    UpdateWarningBanner();
                    UpdateCaption();
                });
            }
        });
    }

    private void OnListBoxSelectionChanged(object sender, WpfControls.SelectionChangedEventArgs e)
    {
        if (_suppressListSelection) return;
        if (_listBox.SelectedItem is not ModelRowItem picked) return;

        if (!string.Equals(_selectedModelId, picked.Id, StringComparison.Ordinal))
        {
            _selectedModelId = picked.Id;
            _selectedIdText.Text = picked.Id;
            _selectedIdText.ToolTip = picked.Id;
            UpdateRowSelectionVisuals();
            UpdateWarningBanner();
            SelectionChanged?.Invoke(picked.Id);
        }
    }

    private void RebuildFilteredRows()
    {
        string query = (_searchBox.Text ?? string.Empty).Trim();
        _suppressListSelection = true;
        try
        {
            _visibleRows.Clear();
            ModelRowItem? selectedRow = null;
            foreach (var model in _allModels)
            {
                if (!model.Matches(query)) continue;
                bool isSel = string.Equals(model.Id, _selectedModelId, StringComparison.OrdinalIgnoreCase);
                string tooltip = model.Pricing?.ChatPriceDetail is { Length: > 0 } detail
                    ? $"{model.Id}\n{detail}"
                    : model.Id;
                var row = new ModelRowItem(model.Id, model.Name, model.ChatPriceLabel, tooltip, isSel);
                _visibleRows.Add(row);
                if (isSel) selectedRow = row;
            }
            _listBox.SelectedItem = selectedRow;
        }
        finally
        {
            _suppressListSelection = false;
        }
        UpdateCaption();
    }

    private void UpdateRowSelectionVisuals()
    {
        _suppressListSelection = true;
        try
        {
            ModelRowItem? match = null;
            foreach (var row in _visibleRows)
            {
                bool isSel = string.Equals(row.Id, _selectedModelId, StringComparison.OrdinalIgnoreCase);
                row.IsSelected = isSel;
                if (isSel) match = row;
            }
            _listBox.SelectedItem = match;
        }
        finally
        {
            _suppressListSelection = false;
        }
    }

    private void UpdateLoadingUi()
    {
        _refreshButton.IsEnabled = !_isLoading;
        _refreshButton.Content = _isLoading ? "..." : "\u21BB";
    }

    private void UpdateWarningBanner()
    {
        if (!string.IsNullOrEmpty(_fetchError))
        {
            _warningText.Text = "Could not refresh the OpenRouter catalog. Your current model ID will still be used.";
            _warningBanner.Visibility = Wpf.Visibility.Visible;
            return;
        }

        if (!_isLoading && _allModels.Count > 0 && !string.IsNullOrWhiteSpace(_selectedModelId))
        {
            bool found = _allModels.Any(m => string.Equals(m.Id, _selectedModelId, StringComparison.OrdinalIgnoreCase));
            if (!found)
            {
                _warningText.Text = $"Selected model \"{_selectedModelId}\" is not in the live vision and tool-calling catalog.";
                _warningBanner.Visibility = Wpf.Visibility.Visible;
                return;
            }
        }

        _warningBanner.Visibility = Wpf.Visibility.Collapsed;
    }

    private void UpdateCaption()
    {
        if (_isLoading && _allModels.Count == 0)
        {
            _captionText.Text = "Loading OpenRouter models...";
            return;
        }

        if (_allModels.Count == 0)
        {
            _captionText.Text = string.IsNullOrEmpty(_fetchError)
                ? "No compatible models loaded yet."
                : "OpenRouter model list unavailable. Click refresh to retry.";
            return;
        }

        string query = (_searchBox.Text ?? string.Empty).Trim();
        _captionText.Text = query.Length > 0
            ? $"{_visibleRows.Count} of {_allModels.Count} models with image input and tool calling"
            : $"{_allModels.Count} models with image input and tool calling";
    }

    private static WpfControls.ListBox CreateModelListBox(ObservableCollection<ModelRowItem> source, double height)
    {
        var lb = new WpfControls.ListBox
        {
            Height = height,
            ItemsSource = source,
            Background = WpfHelpers.TransparentBrush,
            BorderThickness = new Wpf.Thickness(0),
            Padding = new Wpf.Thickness(2),
            ItemTemplate = BuildRowTemplate(),
            ItemContainerStyle = BuildRowContainerStyle(),
            SelectionMode = WpfControls.SelectionMode.Single
        };
        WpfControls.VirtualizingPanel.SetIsVirtualizing(lb, true);
        WpfControls.VirtualizingPanel.SetVirtualizationMode(lb, WpfControls.VirtualizationMode.Recycling);
        WpfControls.ScrollViewer.SetHorizontalScrollBarVisibility(lb, WpfControls.ScrollBarVisibility.Disabled);
        WpfControls.ScrollViewer.SetVerticalScrollBarVisibility(lb, WpfControls.ScrollBarVisibility.Auto);
        WpfControls.ScrollViewer.SetCanContentScroll(lb, true);
        return lb;
    }

    private static Wpf.DataTemplate BuildRowTemplate()
    {
        var template = new Wpf.DataTemplate(typeof(ModelRowItem));

        var grid = new Wpf.FrameworkElementFactory(typeof(WpfControls.Grid));
        grid.SetValue(Wpf.FrameworkElement.MarginProperty, new Wpf.Thickness(6, 4, 6, 4));
        grid.SetBinding(Wpf.FrameworkElement.ToolTipProperty, new WpfData.Binding(nameof(ModelRowItem.Tooltip)));

        var col0 = new Wpf.FrameworkElementFactory(typeof(WpfControls.ColumnDefinition));
        col0.SetValue(WpfControls.ColumnDefinition.WidthProperty, new Wpf.GridLength(1, Wpf.GridUnitType.Star));
        var col1 = new Wpf.FrameworkElementFactory(typeof(WpfControls.ColumnDefinition));
        col1.SetValue(WpfControls.ColumnDefinition.WidthProperty, Wpf.GridLength.Auto);
        var col2 = new Wpf.FrameworkElementFactory(typeof(WpfControls.ColumnDefinition));
        col2.SetValue(WpfControls.ColumnDefinition.WidthProperty, Wpf.GridLength.Auto);
        grid.AppendChild(col0);
        grid.AppendChild(col1);
        grid.AppendChild(col2);

        var textStack = new Wpf.FrameworkElementFactory(typeof(WpfControls.StackPanel));
        textStack.SetValue(WpfControls.StackPanel.OrientationProperty, WpfControls.Orientation.Vertical);
        textStack.SetValue(WpfControls.Grid.ColumnProperty, 0);

        var nameText = new Wpf.FrameworkElementFactory(typeof(WpfControls.TextBlock));
        nameText.SetBinding(WpfControls.TextBlock.TextProperty, new WpfData.Binding(nameof(ModelRowItem.Name)));
        nameText.SetValue(WpfControls.TextBlock.FontFamilyProperty, WpfHelpers.UiFont);
        nameText.SetValue(WpfControls.TextBlock.FontSizeProperty, 11.5);
        nameText.SetValue(WpfControls.TextBlock.FontWeightProperty, Wpf.FontWeights.Medium);
        nameText.SetValue(WpfControls.TextBlock.ForegroundProperty, WpfHelpers.TextPrimaryBrush);
        nameText.SetValue(WpfControls.TextBlock.TextTrimmingProperty, Wpf.TextTrimming.CharacterEllipsis);
        textStack.AppendChild(nameText);

        var idText = new Wpf.FrameworkElementFactory(typeof(WpfControls.TextBlock));
        idText.SetBinding(WpfControls.TextBlock.TextProperty, new WpfData.Binding(nameof(ModelRowItem.Id)));
        idText.SetValue(WpfControls.TextBlock.FontFamilyProperty, WpfHelpers.MonoFont);
        idText.SetValue(WpfControls.TextBlock.FontSizeProperty, 10.0);
        idText.SetValue(WpfControls.TextBlock.ForegroundProperty, WpfHelpers.TextMutedBrush);
        idText.SetValue(WpfControls.TextBlock.TextTrimmingProperty, Wpf.TextTrimming.CharacterEllipsis);
        textStack.AppendChild(idText);

        grid.AppendChild(textStack);

        var priceText = new Wpf.FrameworkElementFactory(typeof(WpfControls.TextBlock));
        priceText.SetBinding(WpfControls.TextBlock.TextProperty, new WpfData.Binding(nameof(ModelRowItem.PriceLabel)));
        priceText.SetBinding(Wpf.UIElement.VisibilityProperty, new WpfData.Binding(nameof(ModelRowItem.PriceVisibility)));
        priceText.SetValue(WpfControls.TextBlock.FontFamilyProperty, WpfHelpers.MonoFont);
        priceText.SetValue(WpfControls.TextBlock.FontSizeProperty, 9.8);
        priceText.SetValue(WpfControls.TextBlock.ForegroundProperty, WpfHelpers.TextSecondaryBrush);
        priceText.SetValue(Wpf.FrameworkElement.VerticalAlignmentProperty, Wpf.VerticalAlignment.Center);
        priceText.SetValue(Wpf.FrameworkElement.MarginProperty, new Wpf.Thickness(8, 0, 2, 0));
        priceText.SetValue(WpfControls.Grid.ColumnProperty, 1);
        grid.AppendChild(priceText);

        var checkText = new Wpf.FrameworkElementFactory(typeof(WpfControls.TextBlock));
        checkText.SetValue(WpfControls.TextBlock.TextProperty, "\u2713");
        checkText.SetValue(WpfControls.TextBlock.FontFamilyProperty, WpfHelpers.UiFont);
        checkText.SetValue(WpfControls.TextBlock.FontSizeProperty, 12.5);
        checkText.SetValue(WpfControls.TextBlock.FontWeightProperty, Wpf.FontWeights.Bold);
        checkText.SetValue(WpfControls.TextBlock.ForegroundProperty, WpfHelpers.AccentBlueBrush);
        checkText.SetValue(Wpf.FrameworkElement.VerticalAlignmentProperty, Wpf.VerticalAlignment.Center);
        checkText.SetValue(Wpf.FrameworkElement.MarginProperty, new Wpf.Thickness(6, 0, 2, 0));
        checkText.SetValue(WpfControls.Grid.ColumnProperty, 2);
        checkText.SetBinding(Wpf.UIElement.VisibilityProperty, new WpfData.Binding(nameof(ModelRowItem.CheckVisibility)));
        grid.AppendChild(checkText);

        template.VisualTree = grid;
        return template;
    }

    private static Wpf.Style BuildRowContainerStyle()
    {
        var style = new Wpf.Style(typeof(WpfControls.ListBoxItem));
        style.Setters.Add(new Wpf.Setter(WpfControls.Control.HorizontalContentAlignmentProperty, Wpf.HorizontalAlignment.Stretch));
        style.Setters.Add(new Wpf.Setter(WpfControls.Control.PaddingProperty, new Wpf.Thickness(0)));
        style.Setters.Add(new Wpf.Setter(Wpf.FrameworkElement.MarginProperty, new Wpf.Thickness(0, 1, 0, 1)));
        style.Setters.Add(new Wpf.Setter(Wpf.FrameworkElement.CursorProperty, WpfInput.Cursors.Hand));
        style.Setters.Add(new Wpf.Setter(Wpf.FrameworkElement.FocusVisualStyleProperty, null));

        var template = new WpfControls.ControlTemplate(typeof(WpfControls.ListBoxItem));
        var border = new Wpf.FrameworkElementFactory(typeof(WpfControls.Border))
        {
            Name = "rowBd"
        };
        border.SetValue(WpfControls.Border.CornerRadiusProperty, new Wpf.CornerRadius(6));
        border.SetValue(WpfControls.Border.BackgroundProperty, WpfHelpers.TransparentBrush);
        border.SetValue(Wpf.UIElement.SnapsToDevicePixelsProperty, true);

        var presenter = new Wpf.FrameworkElementFactory(typeof(WpfControls.ContentPresenter));
        border.AppendChild(presenter);
        template.VisualTree = border;

        var hoverTrigger = new Wpf.Trigger
        {
            Property = Wpf.UIElement.IsMouseOverProperty,
            Value = true
        };
        hoverTrigger.Setters.Add(new Wpf.Setter(WpfControls.Border.BackgroundProperty, WpfHelpers.HexBrush("#18FFFFFF"), "rowBd"));
        template.Triggers.Add(hoverTrigger);

        var selectedTrigger = new Wpf.Trigger
        {
            Property = WpfControls.ListBoxItem.IsSelectedProperty,
            Value = true
        };
        selectedTrigger.Setters.Add(new Wpf.Setter(WpfControls.Border.BackgroundProperty, WpfHelpers.AccentBlueTintBrush, "rowBd"));
        template.Triggers.Add(selectedTrigger);

        style.Setters.Add(new Wpf.Setter(WpfControls.Control.TemplateProperty, template));
        return style;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _fetchGeneration++;
        try { _fetchCts?.Cancel(); } catch { }
        try { _fetchCts?.Dispose(); } catch { }
        _fetchCts = null;
    }
}
