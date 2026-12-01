using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;

namespace Isle.Core;

/// <summary>
/// Four languages: English (the source text), Russian, Ukrainian, French.
/// Code calls Loc.T("English text"); XAML is translated after loading by walking the element tree,
/// remembering each element's English so the language can be switched live.
/// </summary>
public static partial class Loc
{
    public static readonly string[] Languages = { "en", "ru", "uk", "fr" };
    public static string Lang { get; private set; } = "en";
    public static CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo("en-GB");

    /// <summary>"" → the Windows display language when it is one of ours, otherwise English.</summary>
    public static void Set(string lang)
    {
        if (string.IsNullOrEmpty(lang))
        {
            var sys = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            lang = Languages.Contains(sys) ? sys : "en";
        }
        if (!Languages.Contains(lang)) lang = "en";
        Lang = lang;
        Culture = CultureInfo.GetCultureInfo(lang switch { "ru" => "ru-RU", "uk" => "uk-UA", "fr" => "fr-FR", _ => "en-GB" });
    }

    public static string T(string en)
    {
        if (string.IsNullOrEmpty(en) || Lang == "en") return en;
        if (!Data.TryGetValue(en, out var t)) return en;
        var s = Lang switch { "ru" => t.Ru, "uk" => t.Uk, "fr" => t.Fr, _ => en };
        return string.IsNullOrEmpty(s) ? en : s;
    }

    // ---------------- XAML ----------------
    private sealed class Orig { public string Text, Content, Tip, Header; }
    private static readonly ConditionalWeakTable<DependencyObject, Orig> Originals = new();

    public static void Apply(DependencyObject root)
    {
        if (root == null) return;
        var o = Originals.GetValue(root, _ => new Orig());

        switch (root)
        {
            case TextBlock tb when BindingOperations.GetBindingExpression(tb, TextBlock.TextProperty) == null
                                  && tb.Inlines.Count <= 1 && !(tb.Inlines.FirstInline is Run r0 && BindingOperations.GetBindingExpression(r0, Run.TextProperty) != null):
                o.Text ??= tb.Text;
                if (!string.IsNullOrWhiteSpace(o.Text) && Data.ContainsKey(o.Text)) tb.Text = T(o.Text);
                break;
            case HeaderedItemsControl hi when hi.Header is string h:
                o.Header ??= h;
                hi.Header = T(o.Header);
                break;
            case ContentControl cc when cc.Content is string c:
                o.Content ??= c;
                if (Data.ContainsKey(o.Content)) cc.Content = T(o.Content);
                break;
        }
        if (root is FrameworkElement fe && (fe.ToolTip is string || o.Tip != null))
        {
            o.Tip ??= fe.ToolTip as string;
            if (o.Tip != null && Data.ContainsKey(o.Tip)) fe.ToolTip = T(o.Tip);
        }
        if (root is FrameworkElement f2 && f2.ContextMenu != null) Apply(f2.ContextMenu);

        foreach (var child in LogicalTreeHelper.GetChildren(root))
            if (child is DependencyObject d) Apply(d);
    }
}
