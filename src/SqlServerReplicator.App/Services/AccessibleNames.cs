using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;

namespace SqlServerReplicator.App.Services;

/// <summary>
/// Gives list items and input fields names for screen readers and UI Automation, in one place instead of in every view.
/// <list type="bullet">
/// <item>Without a name, Windows reads a list item's data object as text, so a list of servers sounds like
/// "SqlServerReplicator.App.ViewModels.ServerItemViewModel". Items are named from their spoken name, title or name, followed by
/// their state when they have one ("SQL01, Connected"), and follow changes to them.</item>
/// <item>Input fields are named by the label right above them (the app's forms put a FieldLabel text just before each
/// field), or else by their placeholder text. Fields that fit neither get AutomationProperties.Name in XAML.</item>
/// </list>
/// Anything that already has a name keeps it.
/// </summary>
internal static class AccessibleNames
{
    private static readonly string[] NameProperties = ["SpokenName", "Title", "EffectiveName", "Name", "DisplayName", "Label", "Table", "Column", "Text"];
    private static readonly string[] DetailProperties = ["StateText", "StatusText", "Value"];
    private static readonly ConcurrentDictionary<Type, (string? Name, string? Detail)> Paths = new();

    private static readonly DependencyProperty NamedProperty =
        DependencyProperty.RegisterAttached("Named", typeof(bool), typeof(AccessibleNames), new PropertyMetadata(false));

    /// <summary>
    /// Call once, before the App is created (the metadata has to be in place before WPF first uses these types).
    /// Every list item gets its data through DataContext, and every field inherits one when it's added to a window, so
    /// watching that property catches each of them, including reused items. (A class handler for Loaded wouldn't: WPF
    /// only raises Loaded on elements that have a handler of their own.)
    /// </summary>
    public static void Register()
    {
        Watch(typeof(ListBoxItem), OnItemDataContextChanged);
        Watch(typeof(TextBox), OnFieldDataContextChanged);
        Watch(typeof(PasswordBox), OnFieldDataContextChanged);
        Watch(typeof(ComboBox), OnFieldDataContextChanged);
        Watch(typeof(System.Windows.Controls.Primitives.ButtonBase), OnFieldDataContextChanged);
    }

    private static void Watch(Type type, PropertyChangedCallback changed)
    {
        try
        {
            FrameworkElement.DataContextProperty.OverrideMetadata(type,
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits, changed));
        }
        catch (ArgumentException)
        {
            // WPF already used the type's metadata. Names are a help, not a reason to stop the app.
        }
    }

    /// <summary>The properties an item's name is read from, for tests and for checking a new item type.</summary>
    public static (string? Name, string? Detail) PathsFor(Type type) => Paths.GetOrAdd(type, static type =>
    {
        static string? First(Type type, string[] names) =>
            names.FirstOrDefault(name => type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) is { PropertyType: var t, CanRead: true } && t == typeof(string));

        return (First(type, NameProperties), First(type, DetailProperties));
    });

    private static void OnFieldDataContextChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not FrameworkElement field || (bool)field.GetValue(NamedProperty))
        {
            return;
        }

        // The field may not be in its panel yet; by the time the window lays out, it is.
        field.SetValue(NamedProperty, true);
        field.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Label(field));
    }

    private static void Label(FrameworkElement field)
    {
        if (!string.IsNullOrEmpty(AutomationProperties.GetName(field)) || AutomationProperties.GetLabeledBy(field) is not null)
        {
            return;
        }

        if (field is Wpf.Ui.Controls.TitleBarButton caption)
        {
            // The window's own buttons show only an icon.
            AutomationProperties.SetName(caption, caption.ButtonType.ToString());
        }
        else if (field.TemplatedParent is Wpf.Ui.Controls.CardExpander { Header: DependencyObject header } && FirstText(header) is { } expanderTitle)
        {
            // The button that opens a card: it's named by the card's title.
            AutomationProperties.SetLabeledBy(field, expanderTitle);
        }
        else if (field is ContentControl control)
        {
            // Buttons, check boxes and radio buttons with text as content are named by it already. Ones that hold a
            // panel (a title with a description under it) aren't: they're named by their first text, the title.
            if (control.Content is Panel content && FirstText(content) is { } title)
            {
                AutomationProperties.SetLabeledBy(control, title);
            }
            else if (control.Content is null && CardTitle(field) is { } cardTitle)
            {
                // A switch on a settings card has no text of its own: it's named by the card's title ("Start with Windows").
                AutomationProperties.SetLabeledBy(control, cardTitle);
            }
        }
        else if (field.TemplatedParent is ComboBox combo)
        {
            // The text part of an editable combo box: it's named like the combo box.
            AutomationProperties.SetLabeledBy(field, combo);
        }
        else if (field.Parent is Panel panel && panel.Children.IndexOf(field) is > 0 and var index && panel.Children[index - 1] is TextBlock label)
        {
            AutomationProperties.SetLabeledBy(field, label);
        }
        else if (field is Wpf.Ui.Controls.TextBox { PlaceholderText: { Length: > 0 } placeholder })
        {
            AutomationProperties.SetName(field, placeholder);
        }
    }

    /// <summary>
    /// The title of the card a control sits on: the first text of its header. The control may be the card's content,
    /// next to other controls in a panel there, or in the header of a card that expands.
    /// </summary>
    private static TextBlock? CardTitle(FrameworkElement field)
    {
        var parent = LogicalTreeHelper.GetParent(field);
        for (var depth = 0; parent is not null && depth < 3; depth++, parent = LogicalTreeHelper.GetParent(parent))
        {
            var header = parent switch
            {
                Wpf.Ui.Controls.CardControl card => card.Header,
                Wpf.Ui.Controls.CardExpander expander => expander.Header,
                _ => null,
            };
            if (header is DependencyObject element)
            {
                return element as TextBlock ?? FirstText(element);
            }
        }

        return null;
    }

    private static TextBlock? FirstText(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            if (child is TextBlock text)
            {
                return text;
            }

            if (FirstText(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static void OnItemDataContextChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not ListBoxItem item)
        {
            return;
        }

        // A name set in XAML or by the item's style wins; once named here, the item is named here again for new data.
        if (!(bool)item.GetValue(NamedProperty) &&
            DependencyPropertyHelper.GetValueSource(item, AutomationProperties.NameProperty).BaseValueSource != BaseValueSource.Default)
        {
            return;
        }

        item.SetValue(NamedProperty, true);
        Bind(item);
    }

    private static void Bind(ListBoxItem item)
    {
        if (item.DataContext is null or string || PathsFor(item.DataContext.GetType()) is not { Name: { } name } paths)
        {
            item.ClearValue(AutomationProperties.NameProperty);
            return;
        }

        var binding = new MultiBinding { Converter = JoinConverter.Instance, Mode = BindingMode.OneWay };
        binding.Bindings.Add(new Binding(name));
        if (paths.Detail is { } detail)
        {
            binding.Bindings.Add(new Binding(detail));
        }

        item.SetBinding(AutomationProperties.NameProperty, binding);
    }

    private sealed class JoinConverter : IMultiValueConverter
    {
        public static readonly JoinConverter Instance = new();

        public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture) =>
            string.Join(", ", values.OfType<string>().Where(value => !string.IsNullOrWhiteSpace(value)));

        public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
