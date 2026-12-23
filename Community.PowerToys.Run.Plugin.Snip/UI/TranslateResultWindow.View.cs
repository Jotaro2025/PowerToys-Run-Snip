// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Community.PowerToys.Run.Plugin.Snip.UI;

public sealed partial class TranslateResultWindow
{
    private void StartBusyAnimation()
    {
        if (_closed)
        {
            return;
        }

        _busyAnimating = true;
        _dimLayer.Visibility = Visibility.Visible;
        _scanLine.Visibility = Visibility.Visible;
        _shimmer.Visibility = Visibility.Visible;

        if (_busyStoryboard != null)
        {
            _busyStoryboard.Stop();
            _busyStoryboard.Children.Clear();
        }

        _busyStoryboard = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };

        double stageHeight = _imageStage.ActualHeight > 1 ? _imageStage.ActualHeight : Height;
        double stageWidth = _imageStage.ActualWidth > 1 ? _imageStage.ActualWidth : Width;

        var scanAnim = new DoubleAnimation
        {
            From = -8,
            To = Math.Max(stageHeight, 200) + 8,
            Duration = TimeSpan.FromSeconds(1.8),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(scanAnim, _scanLine);
        Storyboard.SetTargetProperty(scanAnim, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.Y)"));
        _busyStoryboard.Children.Add(scanAnim);

        var shimmerAnim = new DoubleAnimation
        {
            From = -120,
            To = Math.Max(stageWidth, 320) + 40,
            Duration = TimeSpan.FromSeconds(2.4),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(shimmerAnim, _shimmer);
        Storyboard.SetTargetProperty(shimmerAnim, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.X)"));
        _busyStoryboard.Children.Add(shimmerAnim);

        var pulse = new DoubleAnimation
        {
            From = 0.88,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(900),
            AutoReverse = true,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(pulse, _busyBadge);
        Storyboard.SetTargetProperty(pulse, new PropertyPath(UIElement.OpacityProperty));
        _busyStoryboard.Children.Add(pulse);

        _busyStoryboard.Begin();
    }

    private void StopBusyAnimation()
    {
        _busyAnimating = false;
        if (_busyStoryboard != null)
        {
            _busyStoryboard.Stop();
            _busyStoryboard.Children.Clear();
            _busyStoryboard = null;
        }

        _scanLine.Visibility = Visibility.Collapsed;
        _shimmer.Visibility = Visibility.Collapsed;
        _dimLayer.Visibility = Visibility.Collapsed;
        _scanTransform.Y = 0;
        _shimmerTransform.X = -120;
        _busyBadge.BeginAnimation(UIElement.OpacityProperty, null);
        _busyBadge.Opacity = 1;
    }

    private double CurrentEffectiveZoom()
    {
        if (!_zoomFitMode)
        {
            return _zoomFactor;
        }

        double vw = Math.Max(1, _imageScroll.ViewportWidth);
        double vh = Math.Max(1, _imageScroll.ViewportHeight);
        double pw = Math.Max(1, _originalImage.PixelWidth);
        double ph = Math.Max(1, _originalImage.PixelHeight);
        return Math.Min(1.0, Math.Min(vw / pw, vh / ph));
    }

    private void ApplyZoom(double newZoom, Point? anchorInScroll)
    {
        double oldZoom = CurrentEffectiveZoom();
        double clamped = Math.Clamp(newZoom, 0.25, 5.0);
        Point anchor = anchorInScroll ?? new Point(
            _imageScroll.ViewportWidth / 2,
            _imageScroll.ViewportHeight / 2);

        double contentX = (_imageScroll.HorizontalOffset + anchor.X) / Math.Max(0.01, oldZoom);
        double contentY = (_imageScroll.VerticalOffset + anchor.Y) / Math.Max(0.01, oldZoom);

        _zoomFitMode = false;
        _zoomFactor = clamped;
        _imageView.Stretch = Stretch.Fill;
        _imageView.StretchDirection = StretchDirection.Both;
        _imageView.Width = _originalImage.PixelWidth * clamped;
        _imageView.Height = _originalImage.PixelHeight * clamped;
        _imageScroll.UpdateLayout();

        _imageScroll.ScrollToHorizontalOffset((contentX * clamped) - anchor.X);
        _imageScroll.ScrollToVerticalOffset((contentY * clamped) - anchor.Y);
        UpdateZoomCursor();
        _status.Foreground = new SolidColorBrush(Color.FromRgb(100, 100, 108));
        _status.Text = $"{Math.Round(clamped * 100)}%";
    }

    private void ResetZoomToFit()
    {
        _zoomFitMode = true;
        _zoomFactor = 1.0;
        _imageView.Width = double.NaN;
        _imageView.Height = double.NaN;
        _imageView.Stretch = Stretch.Uniform;
        _imageView.StretchDirection = StretchDirection.DownOnly;
        UpdateZoomCursor();
        _status.Text = string.Empty;
    }

    private void UpdateZoomCursor()
    {
        if (_overlay.Visibility == Visibility.Visible)
        {
            return;
        }

        bool canPan = !_zoomFitMode
            && (_imageScroll.ExtentWidth > _imageScroll.ViewportWidth + 1
                || _imageScroll.ExtentHeight > _imageScroll.ViewportHeight + 1);
        _imageScroll.Cursor = canPan ? Cursors.Hand : null;
    }

    private void OnImageMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_overlay.Visibility == Visibility.Visible || e.Delta == 0)
        {
            return;
        }

        double current = CurrentEffectiveZoom();
        double factor = e.Delta > 0 ? 1.15 : 1.0 / 1.15;
        ApplyZoom(current * factor, e.GetPosition(_imageScroll));
        e.Handled = true;
    }

    private void OnImageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_overlay.Visibility == Visibility.Visible)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            if (_zoomFitMode)
            {
                ApplyZoom(1.0, e.GetPosition(_imageScroll));
            }
            else
            {
                ResetZoomToFit();
            }

            e.Handled = true;
            return;
        }

        if (!_zoomFitMode
            && (_imageScroll.ExtentWidth > _imageScroll.ViewportWidth + 1
                || _imageScroll.ExtentHeight > _imageScroll.ViewportHeight + 1))
        {
            _panning = true;
            _panStart = e.GetPosition(_imageScroll);
            _panStartH = _imageScroll.HorizontalOffset;
            _panStartV = _imageScroll.VerticalOffset;
            _imageScroll.CaptureMouse();
            e.Handled = true;
        }
    }

    private void OnImageMouseMove(object sender, MouseEventArgs e)
    {
        if (!_panning)
        {
            return;
        }

        Point pos = e.GetPosition(_imageScroll);
        _imageScroll.ScrollToHorizontalOffset(_panStartH - (pos.X - _panStart.X));
        _imageScroll.ScrollToVerticalOffset(_panStartV - (pos.Y - _panStart.Y));
    }

    private void OnImageMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_panning)
        {
            return;
        }

        _panning = false;
        _imageScroll.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.D0 && Keyboard.Modifiers == ModifierKeys.Control)
        {
            ResetZoomToFit();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            SafeFireAndForget.Run(() => SaveImageAsync(), "TranslateResultWindow.SaveImageAsync (Ctrl+S)", typeof(TranslateResultWindow));
        }
    }
}
