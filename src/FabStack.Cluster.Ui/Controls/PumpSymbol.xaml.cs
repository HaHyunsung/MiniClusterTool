using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using FabStack.Core;

namespace FabStack.Cluster.Ui.Controls
{
    // 펌프 기호. 모양은 XAML에 있고, 여기서는 운전 중일 때 날개(Rotor)를 돌리는 것만 한다
    public partial class PumpSymbol : UserControl
    {
        #region Fields
        private static readonly TimeSpan TurnTime = TimeSpan.FromSeconds(1.2);      // 날개 한 바퀴
        #endregion

        #region Properties
        public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
            nameof(State), typeof(PumpState), typeof(PumpSymbol), new PropertyMetadata(PumpState.Stopped, OnStateChanged));

        public PumpState State { get => (PumpState)GetValue(StateProperty); set => SetValue(StateProperty, value); }
        #endregion

        #region Constructor
        public PumpSymbol()
        {
            InitializeComponent();
        }
        #endregion

        #region Methods
        private static void OnStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            PumpSymbol pump = (PumpSymbol)d;
            bool wasRunning = (PumpState)e.OldValue == PumpState.Running;
            bool isRunning = (PumpState)e.NewValue == PumpState.Running;
            if (wasRunning == isRunning) return;

            if (isRunning)
            {
                double from = pump.Rotor.Angle;
                pump.Rotor.BeginAnimation(RotateTransform.AngleProperty,
                    new DoubleAnimation(from, from + 360.0, new Duration(TurnTime)) { RepeatBehavior = RepeatBehavior.Forever });
            }
            else
            {
                // 멈춘 자리에 그대로 둔다
                double stoppedAt = pump.Rotor.Angle % 360.0;
                pump.Rotor.BeginAnimation(RotateTransform.AngleProperty, null);
                pump.Rotor.Angle = stoppedAt;
            }
        }
        #endregion
    }
}
