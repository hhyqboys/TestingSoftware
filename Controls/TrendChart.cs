// <copyright file=TrendChart company="Sumarte Technology">
// Copyright (c) 2026 All Rights Reserved
// </copyright>
// <summary>轻量趋势曲线控件：标题 + 当前值 + 网格折线 + 时间轴 + 鼠标悬停读数，无第三方依赖，直接 OnRender 绘制。</summary>
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace TestingSoftware.Controls
{
    /// <summary>
    /// 趋势曲线控件：把 <see cref="Values"/> 里的采样点按 <see cref="Minimum"/>~<see cref="Maximum"/>
    /// 映射到绘图区，画成折线并标出最新值；<see cref="Times"/> 提供同一批采样点的时间戳用于 X 轴刻度；
    /// 鼠标移入绘图区时显示竖向游标与该点的时间/数值。数据无效时右上角显示“FF”。
    /// </summary>
    public class TrendChart : FrameworkElement
    {
        /// <summary>标题行高度（像素）。</summary>
        private const double HeaderHeight = 22d;

        /// <summary>X 轴时间刻度行高度（像素）。</summary>
        private const double AxisHeight = 16d;

        /// <summary>数据无效时显示的占位文字（与界面其它通道一致）。</summary>
        private const string StaleText = "FF";

        /// <summary>当前鼠标指向的采样点序号（-1 表示没有悬停）。</summary>
        private int _hoverIndex = -1;

        /// <summary>最近一次鼠标位置的横向坐标，用于判断是否需要重绘。</summary>
        private double _hoverX = double.NaN;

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

        public static readonly DependencyProperty TimesProperty = DependencyProperty.Register(
            nameof(Times), typeof(IEnumerable<DateTime>), typeof(TrendChart),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnTimesChanged));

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

        /// <summary>与 <see cref="Values"/> 一一对应的采样时间（用于 X 轴与悬停读数）。</summary>
        public IEnumerable<DateTime> Times
        {
            get => (IEnumerable<DateTime>)GetValue(TimesProperty);
            set => SetValue(TimesProperty, value);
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

        /// <summary>时间集合变化回调，处理方式与数值集合一致。</summary>
        private static void OnTimesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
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
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            Point position = e.GetPosition(this);
            int index = HitSampleIndex(position);
            if (index == _hoverIndex && Math.Abs(position.X - _hoverX) < 0.5)
            {
                return;
            }

            _hoverIndex = index;
            _hoverX = position.X;
            InvalidateVisual();
        }

        /// <inheritdoc/>
        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverIndex < 0 && double.IsNaN(_hoverX)) return;

            _hoverIndex = -1;
            _hoverX = double.NaN;
            InvalidateVisual();
        }

        /// <inheritdoc/>
        protected override void OnRender(DrawingContext dc)
        {
            double width = ActualWidth;
            double height = ActualHeight;
            if (width < 40 || height < HeaderHeight + AxisHeight + 12) return;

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

            // 绘图区（底部留出时间刻度行）
            Rect plot = new Rect(0, HeaderHeight, width, height - HeaderHeight - AxisHeight - 4);
            if (plot.Width < 20 || plot.Height < 10) return;

            // 透明底色让整块绘图区都能接住鼠标，用于悬停读数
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
            List<DateTime> stamps = Times?.ToList() ?? new List<DateTime>();
            bool hasTime = stamps.Count == samples.Count;

            if (samples.Count == 0)
            {
                FormattedText waiting = MakeText("等待数据…", 12, new SolidColorBrush(Color.FromRgb(0xA8, 0xB2, 0xBF)), dpi);
                dc.DrawText(waiting, new Point(plot.Left + (plot.Width - waiting.Width) / 2, plot.Top + (plot.Height - waiting.Height) / 2));
                return;
            }

            // 只画最近 PlotCapacity 个点，采样点再多也不会挤成一团
            int capacity = Math.Max(2, (int)(plot.Width / 2));
            int start = Math.Max(0, samples.Count - capacity);
            int count = samples.Count - start;

            double stepX = count > 1 ? plot.Width / (count - 1) : 0;

            // X 轴时间刻度：4 个等分位置，显示该采样点的墙钟时间
            if (hasTime)
            {
                DrawTimeAxis(dc, plot, samples.Count, start, count, stamps, dpi);
            }

            if (count < 2)
            {
                return;
            }

            StreamGeometry geometry = new StreamGeometry();
            Point lastPoint = new Point(plot.Left, plot.Bottom);
            Point[] points = new Point[count];
            using (StreamGeometryContext ctx = geometry.Open())
            {
                bool first = true;
                for (int i = 0; i < count; i++)
                {
                    double value = samples[start + i];
                    double ratio = (max - min) == 0 ? 0 : (value - min) / (max - min);
                    ratio = Math.Max(0d, Math.Min(1d, ratio));

                    Point p = new Point(
                        plot.Left + stepX * i,
                        plot.Bottom - plot.Height * ratio);
                    points[i] = p;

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

            // 鼠标悬停：竖线 + 该点圆点 + 时间/数值气泡
            if (_hoverIndex >= start && _hoverIndex < start + count)
            {
                int localIndex = _hoverIndex - start;
                Point hovered = points[localIndex];
                Pen cursorPen = new Pen(new SolidColorBrush(Color.FromRgb(0x9A, 0xA6, 0xB6)), 1)
                {
                    DashStyle = new DashStyle(new double[] { 3, 3 }, 0)
                };
                dc.DrawLine(cursorPen, new Point(hovered.X, plot.Top), new Point(hovered.X, plot.Bottom));
                dc.DrawEllipse(Accent, new Pen(Brushes.White, 1.5), hovered, 3.5, 3.5);

                string stampText = hasTime ? stamps[_hoverIndex].ToString("HH:mm:ss", CultureInfo.InvariantCulture) : string.Empty;
                string sampleText = samples[_hoverIndex].ToString(ValueFormat, CultureInfo.CurrentCulture) + (Unit.Length > 0 ? " " + Unit : string.Empty);
                string tooltip = stampText.Length > 0 ? $"{stampText}  {sampleText}" : sampleText;

                FormattedText tipText = MakeText(tooltip, 11, Brushes.White, dpi);
                double tipWidth = tipText.Width + 10;
                double tipHeight = tipText.Height + 5;
                double tipX = hovered.X + 8;
                if (tipX + tipWidth > plot.Right) tipX = hovered.X - 8 - tipWidth;
                tipX = Math.Max(plot.Left + 2, Math.Min(tipX, plot.Right - tipWidth - 2));
                double tipY = plot.Top + 3;

                dc.DrawRoundedRectangle(
                    new SolidColorBrush(Color.FromArgb(0xD8, 0x33, 0x3D, 0x4D)),
                    null,
                    new Rect(tipX, tipY, tipWidth, tipHeight),
                    3,
                    3);
                dc.DrawText(tipText, new Point(tipX + 5, tipY + 2.5));
            }
        }

        /// <summary>
        /// 画 X 轴时间刻度：左端、1/3、2/3、右端各一个 HH:mm:ss 标签（首尾对齐绘图区边缘）。
        /// </summary>
        private static void DrawTimeAxis(
            DrawingContext dc,
            Rect plot,
            int totalSamples,
            int start,
            int count,
            List<DateTime> stamps,
            double dpi)
        {
            Brush axisBrush = new SolidColorBrush(Color.FromRgb(0x8A, 0x96, 0xA6));
            Pen tickPen = new Pen(new SolidColorBrush(Color.FromRgb(0xDC, 0xE2, 0xEB)), 1);

            int tickCount = 4;
            for (int i = 0; i < tickCount; i++)
            {
                int sampleIndex = count <= 1
                    ? start
                    : start + (int)Math.Round((count - 1) * i / (double)(tickCount - 1));
                sampleIndex = Math.Max(0, Math.Min(totalSamples - 1, sampleIndex));

                double x = count <= 1 ? plot.Left : plot.Left + plot.Width * i / (double)(tickCount - 1);
                dc.DrawLine(tickPen, new Point(x, plot.Bottom), new Point(x, plot.Bottom + 3));

                FormattedText label = MakeText(stamps[sampleIndex].ToString("HH:mm:ss", CultureInfo.InvariantCulture), 10, axisBrush, dpi);
                double labelX = x - label.Width / 2;
                labelX = Math.Max(plot.Left, Math.Min(labelX, plot.Right - label.Width));
                dc.DrawText(label, new Point(labelX, plot.Bottom + 4));
            }
        }

        /// <summary>
        /// 把鼠标横向位置换算成采样点序号；不在绘图区内返回 -1。
        /// </summary>
        private int HitSampleIndex(Point position)
        {
            double width = ActualWidth;
            double height = ActualHeight;
            Rect plot = new Rect(0, HeaderHeight, width, height - HeaderHeight - AxisHeight - 4);
            if (!plot.Contains(position)) return -1;

            List<double> samples = Values?.ToList() ?? new List<double>();
            if (samples.Count == 0) return -1;

            int capacity = Math.Max(2, (int)(plot.Width / 2));
            int start = Math.Max(0, samples.Count - capacity);
            int count = samples.Count - start;
            if (count < 1) return -1;
            if (count == 1) return start;

            double stepX = plot.Width / (count - 1);
            if (stepX <= 0) return start;

            int local = (int)Math.Round((position.X - plot.Left) / stepX);
            local = Math.Max(0, Math.Min(count - 1, local));
            return start + local;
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
