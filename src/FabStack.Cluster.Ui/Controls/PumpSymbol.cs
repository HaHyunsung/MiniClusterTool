using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FabStack.Cluster.Ui.Controls
{
    // 펌프 기호: 둥근 몸통 안에 날개 세 개. 운전 중이면 날개가 돈다.
    // 원점(0,0)이 펌프 중심이다. 둥근 모양이라 챔버 그림과 같이 돌려 놓아도 된다
    public sealed class PumpSymbol : FrameworkElement
    {
        #region Fields
        private static readonly TimeSpan TurnTime = TimeSpan.FromSeconds(1.2);      // 날개 한 바퀴

        private static readonly Brush InsideBrush = Frozen("#F8FAFC");
        private static readonly Brush BladeBrush = Frozen("#243B53");
        private static readonly Pen OutlinePen = FrozenPen(BladeBrush, 1.5);
        private static readonly Pen BladePen = FrozenPen(BladeBrush, 4.5);
        #endregion

        #region Dependency properties
        // 몸통 색 (운전 상태에 따라 밖에서 정한다)
        public static readonly DependencyProperty BodyProperty = DependencyProperty.Register(
            nameof(Body), typeof(Brush), typeof(PumpSymbol), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty IsRunningProperty = DependencyProperty.Register(
            nameof(IsRunning), typeof(bool), typeof(PumpSymbol), new PropertyMetadata(false, OnIsRunningChanged));

        public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(
            nameof(Radius), typeof(double), typeof(PumpSymbol), new FrameworkPropertyMetadata(18.0, FrameworkPropertyMetadataOptions.AffectsRender));

        // 날개가 지금 돌아가 있는 각도. 애니메이션이 움직인다
        public static readonly DependencyProperty SpinProperty = DependencyProperty.Register(
            nameof(Spin), typeof(double), typeof(PumpSymbol), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public Brush Body { get => (Brush)GetValue(BodyProperty); set => SetValue(BodyProperty, value); }
        public bool IsRunning { get => (bool)GetValue(IsRunningProperty); set => SetValue(IsRunningProperty, value); }
        public double Radius { get => (double)GetValue(RadiusProperty); set => SetValue(RadiusProperty, value); }
        public double Spin { get => (double)GetValue(SpinProperty); set => SetValue(SpinProperty, value); }
        #endregion

        #region Methods
        private static void OnIsRunningChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            PumpSymbol pump = (PumpSymbol)d;
            if ((bool)e.NewValue)
            {
                double from = pump.Spin;
                pump.BeginAnimation(SpinProperty, new DoubleAnimation(from, from + 360.0, new Duration(TurnTime)) { RepeatBehavior = RepeatBehavior.Forever });
            }
            else
            {
                // 멈춘 자리에 그대로 둔다
                double stoppedAt = pump.Spin % 360.0;
                pump.BeginAnimation(SpinProperty, null);
                pump.Spin = stoppedAt;
            }
        }

        protected override void OnRender(DrawingContext drawing)
        {
            Point center = new Point(0, 0);
            double radius = Radius;
            double inside = radius * 0.68;
            double blade = inside - 2.5;

            drawing.DrawEllipse(Body, OutlinePen, center, radius, radius);
            drawing.DrawEllipse(InsideBrush, OutlinePen, center, inside, inside);

            for (int i = 0; i < 3; i++)
            {
                double radians = (Spin + i * 120.0) * Math.PI / 180.0;
                drawing.DrawLine(BladePen, center, new Point(Math.Cos(radians) * blade, Math.Sin(radians) * blade));
            }
            drawing.DrawEllipse(BladeBrush, null, center, 3.5, 3.5);
        }

        private static Brush Frozen(string color)
        {
            SolidColorBrush brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }

        private static Pen FrozenPen(Brush brush, double thickness)
        {
            Pen pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            return pen;
        }
        #endregion
    }
}
