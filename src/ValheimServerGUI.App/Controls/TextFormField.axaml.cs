using System;
using System.Collections.Specialized;
using System.Linq;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Markup.Xaml;

namespace ValheimServerGUI.App.Controls;

/// <summary>
/// The app's single text field: a caption + help glyph over one text box, with optional <see cref="EndCaps"/>
/// joined to it (e.g. the password's show toggle + copy button). Replaces every raw <see cref="TextBox"/>
/// in the data-bound views so text inputs are sized and styled identically everywhere.
/// </summary>
public partial class TextFormField : FormFieldBase, IFormField<string?>
{
    public static readonly StyledProperty<string?> ValueProperty =
        AvaloniaProperty.Register<TextFormField, string?>(nameof(Value), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<int> MaxLengthProperty =
        AvaloniaProperty.Register<TextFormField, int>(nameof(MaxLength));

    public static readonly StyledProperty<string?> WatermarkProperty =
        AvaloniaProperty.Register<TextFormField, string?>(nameof(Watermark));

    /// <summary>When false the text is masked (password field). Default true (plain text).</summary>
    public static readonly StyledProperty<bool> ShowValueProperty =
        AvaloniaProperty.Register<TextFormField, bool>(nameof(ShowValue), defaultValue: true);

    /// <summary>When true the box accepts newlines and wraps (a text area). Default false.</summary>
    public static readonly StyledProperty<bool> MultilineProperty =
        AvaloniaProperty.Register<TextFormField, bool>(nameof(Multiline));

    /// <summary>Explicit height for the input box (used with <see cref="Multiline"/>). NaN = auto.</summary>
    public static readonly StyledProperty<double> InputHeightProperty =
        AvaloniaProperty.Register<TextFormField, double>(nameof(InputHeight), defaultValue: double.NaN);

    /// <summary>
    /// Enables just the text box (default true). Unlike <c>IsEnabled</c>, which disables the whole field, this
    /// leaves the <see cref="EndCaps"/> usable, e.g. a locked password that can still be shown and copied.
    /// </summary>
    public static readonly StyledProperty<bool> IsInputEnabledProperty =
        AvaloniaProperty.Register<TextFormField, bool>(nameof(IsInputEnabled), defaultValue: true);

    public TextFormField()
    {
        AvaloniaXamlLoader.Load(this);
        EndCaps.CollectionChanged += OnEndCapsChanged;
    }

    /// <summary>Buttons joined to the end of the text box, in order. Each is the box's sibling, so it keeps its own
    /// enabled state when <see cref="IsInputEnabled"/> locks the box.</summary>
    public AvaloniaList<Control> EndCaps { get; } = [];

    // The group's items are the text box followed by the end-caps.
    private void OnEndCapsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var items = this.FindControl<Caprilyn.UI.InputGroup>("Group")!.Items;
        foreach (var cap in items.OfType<Control>().Skip(1).ToList())
            items.Remove(cap);
        foreach (var cap in EndCaps)
            items.Add(cap);
    }

    public string? Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public int MaxLength
    {
        get => GetValue(MaxLengthProperty);
        set => SetValue(MaxLengthProperty, value);
    }

    public string? Watermark
    {
        get => GetValue(WatermarkProperty);
        set => SetValue(WatermarkProperty, value);
    }

    public bool ShowValue
    {
        get => GetValue(ShowValueProperty);
        set => SetValue(ShowValueProperty, value);
    }

    public bool Multiline
    {
        get => GetValue(MultilineProperty);
        set => SetValue(MultilineProperty, value);
    }

    public double InputHeight
    {
        get => GetValue(InputHeightProperty);
        set => SetValue(InputHeightProperty, value);
    }

    public bool IsInputEnabled
    {
        get => GetValue(IsInputEnabledProperty);
        set => SetValue(IsInputEnabledProperty, value);
    }

    /// <inheritdoc />
    public event EventHandler<string?>? ValueChanged;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty) ValueChanged?.Invoke(this, Value);
    }
}
