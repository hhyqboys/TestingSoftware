// <copyright file=TrendChart company="Sumarte Technology">
// Copyright (c) 2026 All Rights Reserved
// </copyright>
// <summary>轻量趋势曲线控件：标题 + 当前值 + 网格折线，无第三方依赖，直接 OnRender 绘制。</summary>
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace TestingSoftware.Controls
{
    /// <summary>
    /// 趋势曲线控件：把 <see cref="Values"/> 里的采样点按 <see cref="Minimum"/>~<see cref="Maximum"/>
    /// 映射到绘图区，画成折线并标出最新值；数据无效时显示“FF”。
    /// </summary>
    public class TrendChart : FrameworkElement
    {
        /// <summary>标题行高度（像素）。</summary>
        private const double HeaderHeight = 22d;

        /// <summary>数据无效时显示的占位文字（与界面其它通道一致）。</summary>
        private const string StaleText = "FF";

        #region 依赖属性

        public static readonly DependencyProperty CaptionProperty = DependencyProperty.Register(
            nameof(Caption), typeof(string), typeof(TrendChart),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
            nameof(Unit), typeof(string), typeof(TrendChart),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
            nameof(Value), typeof(double), typeof(TrendChart),
            new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty ValueFormatProperty = DependencyProperty.Register(
            nameof(ValueFormat), typeof(string), typeof(TrendChart),
            new FrameworkPropertyMetadata("F2", FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
            nameof(Minimum), typeof(double), typeof(TrendChart),
            new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
            nameof(Maximum), typeof(double), typeof(TrendChart),
            new FrameworkPropertyMetadata(10d, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty IsValidProperty = DependencyProperty.Register(
            nameof(IsValid), typeof(bool), typeof(TrendChart),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
            nameof(Accent), typeof(Brush), typeof(TrendChart),
            new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0x2F, 0x6F, 0xD0)), FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(
            nameof(Track), typeof(Brush), typeof(TrendChart),
            new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0xE4, 0xE9, 0xF0)), FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
            nameof(Values), typeof(IEnumerable<double>), typeof(TrendChart),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnValuesChanged));

        /// <summary>标题（显示在左上角）。</summary>
        public string Caption
        {
            get => (string)GetValue(CaptionProperty);
            set => SetValue(CaptionProperty, value);
        }

        /// <summary>单位（显示在数值右侧）。</summary>
        public string Unit
        {
            get => (string)GetValue(UnitProperty);
            set => SetValue(UnitProperty, value);
        }

        /// <summary>当前值（显示在右上角，同时作为曲线末端点）。</summary>
        public double Value
        {
            get => (double)GetValue(ValueProperty);
            set => SetValue(ValueProperty, value);
        }

        /// <summary>数值格式化串。</summary>
        public string ValueFormat
        {
            get => (string)GetValue(ValueFormatProperty);
            set => SetValue(ValueFormatProperty, value);
        }

        /// <summary>纵轴下限。</summary>
        public double Minimum
        {
            get => (double)GetValue(MinimumProperty);
            set => SetValue(MinimumProperty, value);
        }

        /// <summary>纵轴上限。</summary>
        public double Maximum
        {
            get => (double)GetValue(MaximumProperty);
            set => SetValue(MaximumProperty, value);
        }

        /// <summary>数据是否有效；无效时数值位置显示 FF。</summary>
        public bool IsValid
        {
            get => (bool)GetValue(IsValidProperty);
            set => SetValue(IsValidProperty, value);
        }

        /// <summary>曲线颜色。</summary>
        public Brush Accent
        {
            get => (Brush)GetValue(AccentProperty);
            set => SetValue(AccentProperty, value);
        }

        /// <summary>网格与边框颜色。</summary>
        public Brush Track
        {
            get => (Brush)GetValue(TrackProperty);
            set => SetValue(TrackProperty, value);
        }

        /// <summary>曲线采样点（按时间从左到右）。集合变化时自动重绘。</summary>
        public IEnumerable<double> Values
        {
            get => (IEnumerable<double>)GetValue(ValuesProperty);
            set => SetValue(ValuesProperty, value);
        }

        #endregion

        /// <summary>集合变化回调：换绑定时先摘掉旧集合的监听，避免泄漏。</summary>
        private static void OnValuesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            TrendChart chart = (TrendChart)d;
            if (e.OldValue is INotifyCollectionChanged oldCollection)
            {
                oldCollection.CollectionChanged -= chart.OnValuesCollectionChanged;
            }

            if (e.NewValue is INotifyCollectionChanged newCollection)
            {
                newCollection.CollectionChanged += chart.OnValuesCollectionChanged;
            }
        }

        private void OnValuesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            InvalidateVisual();
        }

        /// <inheritdoc/>
        protected override void OnRender(DrawingContext dc)
        {
            double width = ActualWidth;
            double height = ActualHeight;
            if (width < 40 || height < HeaderHeight + 12) return;

            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            // 标题（左上）
            if (Caption.Length > 0)
            {
                FormattedText captionText = MakeText(Caption, 12, new SolidColorBrush(Color.FromRgb(0x5A, 0x66, 0x77)), dpi);
                dc.DrawText(captionText, new Point(0, 2));
            }

            // 当前值 + 单位（右上）
            Brush valueBrush = new SolidColorBrush(Color.FromRgb(0x1B, 0x25, 0x33));
            string valueText = IsValid ? Value.ToString(ValueFormat, CultureInfo.CurrentCulture) : StaleText;
            FormattedText numberText = MakeText(valueText, 15, valueBrush, dpi);
            FormattedText? unitText = Unit.Length > 0
                ? MakeText(Unit, 11, new SolidColorBrush(Color.FromRgb(0x6B, 0x77, 0x88)), dpi)
                : null;

            double right = width;
            if (unitText != null)
            {
                double unitLeft = right - unitText.Width;
                dc.DrawText(unitText, new Point(unitLeft, 6 + numberText.Height - unitText.Height - 1));
                right = unitLeft - 4;
            }

            dc.DrawText(numberText, new Point(right - numberText.Width, 2));

            // 绘图区
            Rect plot = new Rect(0, HeaderHeight, width, height - HeaderHeight - 4);
            if (plot.Width < 20 || plot.Height < 10) return;

            dc.DrawRoundedRectangle(
                new SolidColorBrush(Color.FromRgb(0xF7, 0xF9, 0xFC)),
                new Pen(Track, 1),
                plot,
                3,
                3);

            // 横向网格（4 等分）
            Pen gridPen = new Pen(new SolidColorBrush(Color.FromRgb(0xEC, 0xF0, 0xF5)), 1);
            for (int i = 1; i < 4; i++)
            {
                double y = plot.Top + plot.Height * i / 4d;
                dc.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            }

            double min = Minimum;
            double max = Maximum;
            if (max <= min) max = min + 1;

            List<double> samples = Values?.ToList() ?? new List<double>();
            if (samples.Count < 2) return;

            // 只画最近 PlotCapacity 个点，采样点再多也不会挤成一团
            int capacity = Math.Max(2, (int)(plot.Width / 2));
            int start = Math.Max(0, samples.Count - capacity);
            int count = samples.Count - start;

            double stepX = plot.Width / (count - 1);
            StreamGeometry geometry = new StreamGeometry();
            Point lastPoint = new Point(plot.Left, plot.Bottom);
            using (StreamGeometryContext ctx = geometry.Open())
            {
                bool first = true;
                for (int i = 0; i < count; i++)
                {
                    double value = samples[start + i];
                    double ratio = (value - min) / (max - min);
                    ratio = Math.Max(0d, Math.Min(1d, ratio));

                    Point p = new Point(
                        plot.Left + stepX * i,
                        plot.Bottom - plot.Height * ratio);

                    if (first)
                    {
                        ctx.BeginFigure(p, false, false);
                        first = false;
                    }
                    else
                    {
                        ctx.LineTo(p, true, false);
                    }

                    lastPoint = p;
                }
            }

            geometry.Freeze();
            Pen curvePen = new Pen(Accent, 2)
            {
                LineJoin = PenLineJoin.Round
            };
            dc.DrawGeometry(null, curvePen, geometry);

            // 末端点
            dc.DrawEllipse(Accent, null, lastPoint, 2.5, 2.5);
        }

        /// <summary>构造统一字体的文本对象。</summary>
        private static FormattedText MakeText(string text, double size, Brush brush, double dpi)
        {
            return new FormattedText(
                text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface("Segoe UI"),
                size,
                brush,
                dpi);
        }
    }
}
