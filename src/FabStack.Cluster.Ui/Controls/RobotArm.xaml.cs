using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace FabStack.Cluster.Ui.Controls
{
    // 반송 로봇 그림. 팔과 핸드의 모양은 XAML에 있고, 여기서는 두 가지만 한다:
    // 1) 자세 계산: 지금 각도(Angle)와 뻗은 정도(Extension)로 XAML의 변환(UpperArmTurn 등)에 넣을 값을 구한다
    // 2) 움직임: 목표(TargetAngle, IsExtended)가 바뀌면 접기 → 돌기 → 뻗기 순서로 Angle과 Extension을 움직인다
    //    (뻗은 채로 돌면 챔버 벽을 지나가므로)
    //
    // ViewModel은 "어느 방향"과 "뻗었는가"만 준다. 그 사이의 움직임은 화면의 일이다
    public partial class RobotArm : UserControl
    {
        #region Fields
        // 접기 + 돌기 + 뻗기를 합쳐도 실제 로봇의 한 동작 시간(시뮬레이터 SimTimings.RobotTime, 2초)보다 짧아야
        // 웨이퍼가 팔이 닿기 전에 챔버에 나타나지 않는다
        private static readonly TimeSpan RetractTime = TimeSpan.FromMilliseconds(450);
        private static readonly TimeSpan RotateTime = TimeSpan.FromMilliseconds(650);
        private static readonly TimeSpan ExtendTime = TimeSpan.FromMilliseconds(600);
        #endregion

        #region Properties
        // ViewModel에서 오는 값
        public static readonly DependencyProperty TargetAngleProperty = DependencyProperty.Register(
            nameof(TargetAngle), typeof(double), typeof(RobotArm), new PropertyMetadata(90.0, OnTargetChanged));

        public static readonly DependencyProperty IsExtendedProperty = DependencyProperty.Register(
            nameof(IsExtended), typeof(bool), typeof(RobotArm), new PropertyMetadata(false, OnTargetChanged));

        public static readonly DependencyProperty HasWaferProperty = DependencyProperty.Register(
            nameof(HasWafer), typeof(bool), typeof(RobotArm), new PropertyMetadata(false));

        public static readonly DependencyProperty WaferTextProperty = DependencyProperty.Register(
            nameof(WaferText), typeof(string), typeof(RobotArm), new PropertyMetadata(""));

        public static readonly DependencyProperty WaferStateProperty = DependencyProperty.Register(
            nameof(WaferState), typeof(WaferState), typeof(RobotArm), new PropertyMetadata(WaferState.Unprocessed));

        public static readonly DependencyProperty IsFaultedProperty = DependencyProperty.Register(
            nameof(IsFaulted), typeof(bool), typeof(RobotArm), new PropertyMetadata(false));

        // 배치에 맞추는 치수: 로봇 중심에서 웨이퍼 중심까지의 거리
        public static readonly DependencyProperty RetractedReachProperty = DependencyProperty.Register(
            nameof(RetractedReach), typeof(double), typeof(RobotArm), new PropertyMetadata(72.0, OnPoseChanged));

        public static readonly DependencyProperty ExtendedReachProperty = DependencyProperty.Register(
            nameof(ExtendedReach), typeof(double), typeof(RobotArm), new PropertyMetadata(237.0, OnPoseChanged));

        // 지금 그려지는 자세. 애니메이션이 움직인다
        public static readonly DependencyProperty AngleProperty = DependencyProperty.Register(
            nameof(Angle), typeof(double), typeof(RobotArm), new PropertyMetadata(90.0, OnPoseChanged));

        public static readonly DependencyProperty ExtensionProperty = DependencyProperty.Register(
            nameof(Extension), typeof(double), typeof(RobotArm), new PropertyMetadata(0.0, OnPoseChanged));

        public double TargetAngle { get => (double)GetValue(TargetAngleProperty); set => SetValue(TargetAngleProperty, value); }    // 향할 방향(도). 오른쪽이 0, 시계 방향
        public bool IsExtended { get => (bool)GetValue(IsExtendedProperty); set => SetValue(IsExtendedProperty, value); }          // 그 방향으로 팔을 뻗는가
        public bool HasWafer { get => (bool)GetValue(HasWaferProperty); set => SetValue(HasWaferProperty, value); }
        public string WaferText { get => (string)GetValue(WaferTextProperty); set => SetValue(WaferTextProperty, value); }
        public WaferState WaferState { get => (WaferState)GetValue(WaferStateProperty); set => SetValue(WaferStateProperty, value); }
        public bool IsFaulted { get => (bool)GetValue(IsFaultedProperty); set => SetValue(IsFaultedProperty, value); }
        public double RetractedReach { get => (double)GetValue(RetractedReachProperty); set => SetValue(RetractedReachProperty, value); }  // 접었을 때
        public double ExtendedReach { get => (double)GetValue(ExtendedReachProperty); set => SetValue(ExtendedReachProperty, value); }     // 뻗었을 때 (= 챔버 스테이지 중심까지)
        public double Angle { get => (double)GetValue(AngleProperty); set => SetValue(AngleProperty, value); }
        public double Extension { get => (double)GetValue(ExtensionProperty); set => SetValue(ExtensionProperty, value); }                 // 0 = 접힘, 1 = 뻗음
        #endregion

        #region Constructor
        public RobotArm()
        {
            InitializeComponent();
            UpdatePose();
        }
        #endregion

        #region Methods
        private static void OnTargetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((RobotArm)d).Replan();

        private static void OnPoseChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((RobotArm)d).UpdatePose();

        // 지금 자세(Angle, Extension)를 XAML의 변환 값으로 옮긴다.
        // 두 마디 길이가 같으므로 어깨, 팔꿈치, 손목은 이등변삼각형이다. 팔꿈치가 정면에서 벗어난 각(bend)만 구하면 된다
        private void UpdatePose()
        {
            if (UpperArm is null) return;                               // XAML을 읽기 전 (속성 기본값 설정 중)

            double link = UpperArm.X2;                                  // 팔 한 마디 길이 (XAML이 기준)
            double hand = Canvas.GetLeft(WaferSeat) + WaferSeat.Width / 2.0;    // 손목에서 웨이퍼 중심까지

            double reach = RetractedReach + (ExtendedReach - RetractedReach) * Math.Clamp(Extension, 0.0, 1.0);
            double wristDistance = Math.Clamp(reach - hand, 0.0, link * 2.0);
            double bend = Math.Acos(Math.Clamp(wristDistance / (link * 2.0), 0.0, 1.0)) * 180.0 / Math.PI;

            double facing = Angle * Math.PI / 180.0;
            double upper = (Angle + bend) * Math.PI / 180.0;

            UpperArmTurn.Angle = Angle + bend;
            ElbowAt.X = Math.Cos(upper) * link;
            ElbowAt.Y = Math.Sin(upper) * link;
            ForeArmTurn.Angle = Angle - bend;
            WristAt.X = Math.Cos(facing) * wristDistance;
            WristAt.Y = Math.Sin(facing) * wristDistance;
            HandTurn.Angle = Angle;
            WaferAt.X = Math.Cos(facing) * reach;
            WaferAt.Y = Math.Sin(facing) * reach;
        }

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
        #endregion
    }
}
