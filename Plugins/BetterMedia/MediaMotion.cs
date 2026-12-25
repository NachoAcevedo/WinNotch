using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using WinNotch.Models;

namespace PersonalCards;

/// <summary>Short, interaction-driven transport animations owned by the Media plugin.</summary>
// Interaction adapted from Skylight (MIT); attribution is in LICENSE.Skylight.
internal sealed class MediaMotion : IDisposable
{
    private readonly FrameworkElement _view;
    private readonly MediaInfo _media;
    private readonly List<Action> _undo = new();
    private readonly List<TranslateTransform> _textMoves = new();
    private string _title;
    private int _direction = 1;
    private DateTime _directionUntil;
    private bool _refreshQueued, _disposed;
    private static bool MotionEnabled => SystemParameters.ClientAreaAnimation;

    public MediaMotion(FrameworkElement view, MediaInfo media)
    {
        _view = view;
        _media = media;
        _title = media.Title;
        foreach (string name in new[] { "TitleText", "ArtistText" })
        {
            if (view.FindName(name) is not FrameworkElement text) continue;
            var move = new TranslateTransform();
            AddTransform(text, move);
            _textMoves.Add(move);
        }
        foreach (string name in new[] { "ShuffleButton", "PrevButton", "PlayPauseButton", "NextButton", "RepeatButton", "LyricsButton" })
        {
            if (view.FindName(name) is not Button button) continue;
            var scale = new ScaleTransform(1, 1);
            AddTransform(button, scale);
            int direction = name == "PrevButton" ? -1 : name == "NextButton" ? 1 : 0;
            Action? skip = direction == 0 ? null : AddSkipArrows(button, direction);
            RoutedEventHandler clicked = (_, _) =>
            {
                if (_disposed) return;
                if (direction != 0) { _direction = direction; _directionUntil = DateTime.UtcNow.AddSeconds(4); }
                if (!MotionEnabled) return;
                var animation = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                animation.KeyFrames.Add(new EasingDoubleKeyFrame(.88, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(75)), new CubicEase { EasingMode = EasingMode.EaseOut }));
                animation.KeyFrames.Add(new EasingDoubleKeyFrame(1.025, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(210)), new CubicEase { EasingMode = EasingMode.EaseOut }));
                animation.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(320)), new CubicEase { EasingMode = EasingMode.EaseInOut }));
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation, HandoffBehavior.SnapshotAndReplace);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation, HandoffBehavior.SnapshotAndReplace);
                skip?.Invoke();
            };
            button.AddHandler(Button.ClickEvent, clicked, true);
            _undo.Add(() =>
            {
                button.RemoveHandler(Button.ClickEvent, clicked);
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            });
        }
        _media.PropertyChanged += OnMediaChanged;
    }

    private void AddTransform(FrameworkElement element, Transform motion)
    {
        var original = element.RenderTransform;
        var origin = element.RenderTransformOrigin;
        var group = new TransformGroup();
        group.Children.Add(original);
        group.Children.Add(motion);
        element.RenderTransformOrigin = new Point(.5, .5);
        element.RenderTransform = group;
        _undo.Add(() => { element.RenderTransform = original; element.RenderTransformOrigin = origin; });
    }

    private Action AddSkipArrows(Button button, int direction)
    {
        var original = button.Content;
        var canvas = new Canvas { Width = 22, Height = 16, ClipToBounds = true, IsHitTestVisible = false,
            RenderTransformOrigin = new Point(.5, .5), RenderTransform = new ScaleTransform(direction, 1) };
        var arrows = new List<(TranslateTransform Move, ScaleTransform Scale, int Index)>();
        for (int i = 0; i < 3; i++)
        {
            var arrow = new Path { Data = Geometry.Parse("M 1,2 Q 1,1 2,1.6 L 8,6 Q 9,7 8,8 L 2,12.4 Q 1,13 1,12 Z"),
                Width = 8, Height = 14, Stretch = Stretch.Uniform, RenderTransformOrigin = new Point(.5, .5) };
            arrow.SetBinding(Shape.FillProperty, new System.Windows.Data.Binding(nameof(Control.Foreground)) { Source = button });
            Canvas.SetLeft(arrow, -8 + i * 9);
            Canvas.SetTop(arrow, 1);
            var scale = new ScaleTransform(i == 0 ? 0 : 1, i == 0 ? 0 : 1);
            var move = new TranslateTransform();
            var transform = new TransformGroup();
            transform.Children.Add(scale); transform.Children.Add(move);
            arrow.RenderTransform = transform;
            arrows.Add((move, scale, i));
            canvas.Children.Add(arrow);
        }
        button.Content = canvas;
        _undo.Add(() =>
        {
            foreach (var arrow in arrows)
            {
                arrow.Move.BeginAnimation(TranslateTransform.XProperty, null);
                arrow.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                arrow.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            }
            button.Content = original;
        });
        return () =>
        {
            foreach (var arrow in arrows)
            {
                arrow.Move.BeginAnimation(TranslateTransform.XProperty, Animate(0, 9));
                double from = arrow.Index == 0 ? 0 : 1, to = arrow.Index == 2 ? 0 : 1;
                arrow.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, Animate(from, to));
                arrow.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, Animate(from, to));
            }
        };
    }

    private static DoubleAnimation Animate(double from, double to) => new(from, to, TimeSpan.FromMilliseconds(340))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop };

    private void OnMediaChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(MediaInfo.Title) or nameof(MediaInfo.Artist) or nameof(MediaInfo.HasMedia)) || _disposed || _refreshQueued) return;
        _refreshQueued = true;
        _view.Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            _refreshQueued = false;
            if (_disposed) return;
            bool changed = _title.Length > 0 && _title != _media.Title;
            _title = _media.HasMedia ? _media.Title : "";
            if (!changed || _title.Length == 0) return;
            int direction = DateTime.UtcNow <= _directionUntil ? _direction : 1;
            _directionUntil = DateTime.MinValue;
            if (!_view.IsVisible || !MotionEnabled) return;
            foreach (var move in _textMoves)
                move.BeginAnimation(TranslateTransform.XProperty, Animate(24 * direction, 0));
        }));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _media.PropertyChanged -= OnMediaChanged;
        foreach (var move in _textMoves) move.BeginAnimation(TranslateTransform.XProperty, null);
        for (int i = _undo.Count - 1; i >= 0; i--) _undo[i]();
        _undo.Clear();
    }
}
