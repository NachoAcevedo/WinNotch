using System.Windows;
using WinNotch.Models;

namespace WinNotch.Plugins;

public interface ICardPlugin : IUIPlugin
{
    string CardKey { get; }
    string CardTitle { get; }
    int CardOrder { get; }
    double CardHeight { get; }
    /// <summary>Segoe Fluent Icons glyph for the tab. Null falls back to the CardTitle text.</summary>
    string? CardIcon => null;
}

public abstract class CardPluginBase : PluginBase, ICardPlugin
{
    private UIElement? _view;
    public abstract string CardKey { get; }
    public abstract string CardTitle { get; }
    public abstract int CardOrder { get; }
    public virtual double CardHeight => 160;
    public virtual string? CardIcon => null;
    public override string Version => "1.0.0";
    public override string Author => "Nacho_114";
    protected abstract UIElement CreateCard();
    public UIElement? GetUIElement(UIPluginLocation location) => location == UIPluginLocation.CustomTab
        ? _view ??= CreateCard() : null;
    public virtual void OnNotchStateChanged(NotchState state) { }
}
