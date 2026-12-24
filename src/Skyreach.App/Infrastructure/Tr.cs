using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Markup.Xaml;
using Skyreach.Core.Localization;

namespace Skyreach.App.Infrastructure;

/// <summary>{l:Tr 'Send'} — a translated string that follows language changes.</summary>
public sealed class TrExtension(string key) : MarkupExtension
{
    public string Key { get; set; } = key;

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new ReflectionBinding(nameof(Localizer.Language))
        {
            Source = Localizer.Instance,
            Mode = BindingMode.OneWay,
            Converter = new TranslateConverter(Key),
        };

    private sealed class TranslateConverter(string key) : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Localizer.T(key);
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}

/// <summary>
/// {l:Agent 'Ask {0}'} — a translated string with the name of the agent that runs the main chat. The view model gives it as AgentName.
/// </summary>
public sealed class AgentExtension(string key) : MarkupExtension
{
    public string Key { get; set; } = key;

    public override object ProvideValue(IServiceProvider serviceProvider) => new MultiBinding
    {
        Bindings = [new ReflectionBinding("AgentName"), new ReflectionBinding(nameof(Localizer.Language)) { Source = Localizer.Instance }],
        Converter = new NameConverter(Key),
    };

    private sealed class NameConverter(string key) : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) => Localizer.T(key, values[0] as string ?? "");
    }
}
