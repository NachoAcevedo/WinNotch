using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using WinNotch.Services;

namespace PersonalCards;

internal sealed class AgentUsageView : StackPanel
{
    private readonly AgentUsageReader _reader = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private CancellationTokenSource? _lifetime;
    private string _provider = "Codex";
    private bool _reading;

    public AgentUsageView()
    {
        Margin = new Thickness(0, 0, 0, 7);
        Loaded += (_, _) => Start();
        IsVisibleChanged += (_, _) => { if (IsVisible) Start(); else Stop(); };
        Unloaded += (_, _) => Stop();
        _timer.Tick += async (_, _) => await RefreshAsync();
    }

    public static AgentUsageView AddToMenu(ContextMenu menu, string provider)
    {
        var usage = new AgentUsageView { MinWidth = 280, MaxWidth = 340, Margin = new Thickness(0, 2, 0, 3) };
        usage.SetProvider(provider);
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = usage, Focusable = false, IsHitTestVisible = false, StaysOpenOnClick = true });
        return usage;
    }

    public void SetProvider(string provider)
    {
        if (_provider == provider && Children.Count > 0) return;
        _provider = provider;
        Children.Clear();
        ToolTip = null;
        AddLabel("Uso: el proveedor aún no informó su cuota.");
        if (IsLoaded && IsVisible) _ = RefreshAsync();
    }

    private void Start()
    {
        if (!IsLoaded || !IsVisible) return;
        _lifetime ??= new CancellationTokenSource();
        _timer.Start();
        _ = RefreshAsync();
    }

    private void Stop()
    {
        _timer.Stop();
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
    }

    private async Task RefreshAsync()
    {
        if (_reading || !IsLoaded || !IsVisible) return;
        _reading = true;
        string provider = _provider;
        var token = _lifetime?.Token ?? CancellationToken.None;
        try
        {
            var usage = await Task.Run(() => _reader.Read(provider, token), token);
            if (token.IsCancellationRequested || provider != _provider || !IsVisible) return;
            Children.Clear();
            ToolTip = null;
            if (usage == null) { AddLabel("Uso: el proveedor aún no informó su cuota."); return; }
            ToolTip = $"Cuota informada por {provider} · {usage.ReportedAt.ToLocalTime():g}";
            AddWindow(usage.Short, "Ventana corta");
            AddWindow(usage.Week, "Semanal");
            if (Children.Count == 0) AddLabel("Uso: el proveedor aún no informó su cuota.");
        }
        catch (OperationCanceledException) { }
        finally
        {
            _reading = false;
            if (IsLoaded && IsVisible && (provider != _provider || (token.IsCancellationRequested && _lifetime != null))) _ = RefreshAsync();
        }
    }

    private void AddWindow(AgentUsageWindow? window, string fallbackLabel)
    {
        if (window == null || !double.IsFinite(window.UsedPercent) || window.UsedPercent < 0 || window.UsedPercent > 100) return;
        string label = window.WindowMinutes is int minutes
            ? minutes == 10080 ? "Semanal" : minutes >= 60 && minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes} min"
            : window.Label ?? fallbackLabel;
        var now = DateTimeOffset.UtcNow;
        if (window.Expired(now)) { AddLabel($"{label}: ventana finalizada; esperando datos nuevos."); return; }
        var row = new DockPanel { Margin = new Thickness(0, 3, 0, 2) };
        var reset = Label(window.ResetsAt is { } at ? $"Reinicia {at.ToLocalTime():dd/MM HH:mm}" : "Reinicio no informado");
        reset.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(reset, Dock.Right);
        row.Children.Add(reset);
        row.Children.Add(Label($"{label} · {window.UsedPercent:0.#}% usado"));
        Children.Add(row);
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = window.UsedPercent, Height = 3, BorderThickness = new Thickness(0) };
        bar.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
        bar.SetResourceReference(Control.BackgroundProperty, "SurfaceRaisedBrush");
        System.Windows.Automation.AutomationProperties.SetName(bar, $"{label}: {window.UsedPercent:0.#}% usado");
        Children.Add(bar);
    }

    private static TextBlock Label(string text)
    {
        var label = new TextBlock { Text = text, FontSize = 11, TextWrapping = TextWrapping.Wrap };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        return label;
    }
    private void AddLabel(string text) => Children.Add(Label(text));
}
