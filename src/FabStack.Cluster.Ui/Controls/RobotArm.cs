using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FabStack.Cluster.Ui.Controls
{
    // 반송 로봇을 위에서 본 모습으로 그린다: 중심축 + 두 마디 팔 + 블레이드 + 그 위의 웨이퍼.
    // 원점(0,0)이 로봇 중심이다. 크기가 없는 요소라 Canvas에서 로봇 중심 좌표에 놓으면 된다.
    //
    // ViewModel은 "어느 방향(TargetAngle)"과 "뻗었는가(IsExtended)"만 준다. 그 사이의 움직임은 화면의 일이라 여기서 만든다:
    // 방향이 바뀌면 접기 → 돌기 → 뻗기 순서로 움직인다(뻗은 채로 돌면 챔버 벽을 지나가므로).
    public sealed class RobotArm : FrameworkElement
    {
        #region Fields
        // 접기 + 돌기 + 뻗기를 합쳐도 실제 로봇의 한 동작 시간(시뮬레이터 SimTimings.RobotTime, 2초)보다 짧아야
        // 웨이퍼가 팔이 닿기 전에 챔버에 나타나지 않는다
        private static readonly TimeSpan RetractTime = TimeSpan.FromMilliseconds(450);
        private static readonly TimeSpan RotateTime = TimeSpan.FromMilliseconds(650);
        private static readonly TimeSpan ExtendTime = TimeSpan.FromMilliseconds(600);

        private static readonly Brush LinkBrush = Frozen("#486581");
        private static readonly Brush JointBrush = Frozen("#243B53");
        private static readonly Brush HubBrush = Frozen("#F0F4F8");
        private static readonly Brush BladeBrush = Frozen("#829AB1");
        private static readonly Brush FaultBrush = Frozen("#D64545");
        private static readonly Brush OutlineBrush = Frozen("#102A43");
        private static readonly Typeface WaferTypeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        #endregion

        #region Dependency properties
        // ViewModel에서 오는 값
        public static readonly DependencyProperty TargetAngleProperty = DependencyProperty.Register(
            nameof(TargetAngle), typeof(double), typeof(RobotArm), new PropertyMetadata(90.0, OnTargetChanged));

        public static readonly DependencyProperty IsExtendedProperty = DependencyProperty.Register(
            nameof(IsExtended), typeof(bool), typeof(RobotArm), new PropertyMetadata(false, OnTargetChanged));

        public static readonly DependencyProperty HasWaferProperty = Register(nameof(HasWafer), false);
        public static readonly DependencyProperty WaferTextProperty = Register(nameof(WaferText), "");
        public static readonly DependencyProperty WaferBrushProperty = Register<Brush>(nameof(WaferBrush), Brushes.Gray);
        public static readonly DependencyProperty IsFaultedProperty = Register(nameof(IsFaulted), false);

        // 치수 (모식도의 배치에 맞춘다)
        public static readonly DependencyProperty RetractedReachProperty = Register(nameof(RetractedReach), 72.0);   // 접었을 때 중심에서 웨이퍼 중심까지
        public static readonly DependencyProperty ExtendedReachProperty = Register(nameof(ExtendedReach), 237.0);    // 뻗었을 때 (= 챔버 스테이지 중심까지)
        public static readonly DependencyProperty LinkLengthProperty = Register(nameof(LinkLength), 96.0);
        public static readonly DependencyProperty BladeLengthProperty = Register(nameof(BladeLength), 62.0);
        public static readonly DependencyProperty WaferRadiusProperty = Register(nameof(WaferRadius), 48.0);

        // 지금 그려지는 값. 애니메이션이 움직인다
        public static readonly DependencyProperty AngleProperty = Register(nameof(Angle), 90.0);
        public static readonly DependencyProperty ExtensionProperty = Register(nameof(Extension), 0.0);            // 0 = 접힘, 1 = 뻗음

        public double TargetAngle { get => (double)GetValue(TargetAngleProperty); set => SetValue(TargetAngleProperty, value); }
        public bool IsExtended { get => (bool)GetValue(IsExtendedProperty); set => SetValue(IsExtendedProperty, value); }
        public bool HasWafer { get => (bool)GetValue(HasWaferProperty); set => SetValue(HasWaferProperty, value); }
        public string WaferText { get => (string)GetValue(WaferTextProperty); set => SetValue(WaferTextProperty, value); }
        public Brush WaferBrush { get => (Brush)GetValue(WaferBrushProperty); set => SetValue(WaferBrushProperty, value); }
        public bool IsFaulted { get => (bool)GetValue(IsFaultedProperty); set => SetValue(IsFaultedProperty, value); }
        public double RetractedReach { get => (double)GetValue(RetractedReachProperty); set => SetValue(RetractedReachProperty, value); }
        public double ExtendedReach { get => (double)GetValue(ExtendedReachProperty); set => SetValue(ExtendedReachProperty, value); }
        public double LinkLength { get => (double)GetValue(LinkLengthProperty); set => SetValue(LinkLengthProperty, value); }
        public double BladeLength { get => (double)GetValue(BladeLengthProperty); set => SetValue(BladeLengthProperty, value); }
        public double WaferRadius { get => (double)GetValue(WaferRadiusProperty); set => SetValue(WaferRadiusProperty, value); }
        public double Angle { get => (double)GetValue(AngleProperty); set => SetValue(AngleProperty, value); }
        public double Extension { get => (double)GetValue(ExtensionProperty); set => SetValue(ExtensionProperty, value); }
        #endregion

        #region Methods
        // 값이 바뀌면 다시 그리는 속성 등록
        private static DependencyProperty Register<T>(string name, T defaultValue) =>
            DependencyProperty.Register(name, typeof(T), typeof(RobotArm),
                                        new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender));

        private static void OnTargetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((RobotArm)d).Replan();

        // 지금 자세에서 목표 자세까지의 움직임을 다시 짠다. 움직이는 도중에 목표가 바뀌어도 지금 값에서 이어 간다
        private void Replan()
        {
            double angle = Angle;
            double extension = Extension;
            double targetExtension = IsExtended ? 1.0 : 0.0;
            double turn = ShortestTurn(angle, TargetAngle);
            bool rotate = Math.Abs(turn) > 0.5;

            DoubleAnimationUsingKeyFrames extend = new DoubleAnimationUsingKeyFrames();
            TimeSpan time = TimeSpan.Zero;

            if (rotate)
            {
                // 1) 접기 (팔이 향한 방향은 그대로)  2) 돌기
                time += Scale(RetractTime, extension);
                extend.KeyFrames.Add(Eased(0.0, time));

                DoubleAnimationUsingKeyFrames turnTo = new DoubleAnimationUsingKeyFrames();
                turnTo.KeyFrames.Add(new LinearDoubleKeyFrame(angle, KeyTime.FromTimeSpan(time)));
                time += RotateTime;
                turnTo.KeyFrames.Add(Eased(angle + turn, time));
                extend.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(time)));
                BeginAnimation(AngleProperty, turnTo);

                extension = 0.0;
            }

            // 3) 뻗기 또는 접기
            time += Scale(targetExtension > extension ? ExtendTime : RetractTime, Math.Abs(targetExtension - extension));
            extend.KeyFrames.Add(Eased(targetExtension, time));
            BeginAnimation(ExtensionProperty, extend);
        }

        // from에서 to로 가는 가까운 쪽 회전량 (-180 ~ 180도)
        private static double ShortestTurn(double from, double to)
        {
            double turn = (to - from) % 360.0;
            if (turn > 180.0) turn -= 360.0;
            if (turn < -180.0) turn += 360.0;
            return turn;
        }

        private static TimeSpan Scale(TimeSpan time, double ratio) => TimeSpan.FromMilliseconds(time.TotalMilliseconds * Math.Clamp(ratio, 0.0, 1.0));

        private static EasingDoubleKeyFrame Eased(double value, TimeSpan time) =>
            new EasingDoubleKeyFrame(value, KeyTime.FromTimeSpan(time), new QuadraticEase { EasingMode = EasingMode.EaseInOut });

        protected override void OnRender(DrawingContext drawing)
        {
            double radians = Angle * Math.PI / 180.0;
            Vector forward = new Vector(Math.Cos(radians), Math.Sin(radians));
            Vector side = new Vector(-forward.Y, forward.X);

            // 웨이퍼 중심 → 손목 → 팔꿈치. 두 마디 길이가 같으므로 팔꿈치는 어깨와 손목의 가운데에서 옆으로 벗어난 곳이다
            double reach = RetractedReach + (ExtendedReach - RetractedReach) * Math.Clamp(Extension, 0.0, 1.0);
            double wristDistance = Math.Clamp(reach - BladeLength, 0.0, LinkLength * 2.0);
            double offset = Math.Sqrt(Math.Max(0.0, LinkLength * LinkLength - wristDistance * wristDistance / 4.0));

            Point shoulder = new Point(0, 0);
            Point wrist = shoulder + forward * wristDistance;
            Point elbow = shoulder + forward * (wristDistance / 2.0) + side * offset;
            Point waferCenter = shoulder + forward * reach;

            Brush link = IsFaulted ? FaultBrush : LinkBrush;
            Pen upperArm = RoundPen(link, 18);
            Pen foreArm = RoundPen(link, 14);
            Pen blade = RoundPen(BladeBrush, 12);
            Pen outline = new Pen(OutlineBrush, 1.5);

            // 실제 로봇이 쌓인 순서대로 아래에서 위로 그린다: 어깨 받침 → 위팔 → 아래팔 → 핸드(블레이드) → 웨이퍼.
            // 접었을 때 핸드가 어깨 위를 지나가므로, 이 순서가 아니면 핸드가 팔 밑에 깔려 보인다
            drawing.DrawEllipse(HubBrush, new Pen(JointBrush, 4), shoulder, 24, 24);
            drawing.DrawLine(upperArm, shoulder, elbow);
            drawing.DrawEllipse(IsFaulted ? FaultBrush : JointBrush, null, shoulder, 8, 8);
            drawing.DrawLine(foreArm, elbow, wrist);
            drawing.DrawEllipse(JointBrush, outline, elbow, 8, 8);
            drawing.DrawLine(blade, wrist, waferCenter + forward * 14.0);
            drawing.DrawEllipse(BladeBrush, null, waferCenter, 15, 15);                 // 웨이퍼 받침
            drawing.DrawEllipse(JointBrush, outline, wrist, 7, 7);

            if (!HasWafer) return;

            drawing.DrawEllipse(WaferBrush, outline, waferCenter, WaferRadius, WaferRadius);
            if (string.IsNullOrEmpty(WaferText)) return;

            FormattedText text = new FormattedText(WaferText, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, WaferTypeface, 14,
                                                   Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            drawing.DrawText(text, new Point(waferCenter.X - text.Width / 2.0, waferCenter.Y - text.Height / 2.0));
        }

        private static Pen RoundPen(Brush brush, double thickness)
        {
            Pen pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            return pen;
        }

        private static Brush Frozen(string color)
        {
            SolidColorBrush brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }
        #endregion
    }
}
