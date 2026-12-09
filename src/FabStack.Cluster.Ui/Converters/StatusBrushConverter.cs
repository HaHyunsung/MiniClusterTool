using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using FabStack.Cluster.App;
using FabStack.Core;

namespace FabStack.Cluster.Ui.Converters
{
    // 상태 값(enum, bool)을 색으로 바꾼다. 색은 화면의 일이라 ViewModel이 아니라 여기서 정한다
    public sealed class StatusBrushConverter : IValueConverter
    {
        #region Fields
        private static readonly Brush Green = Frozen("#3EBD93");
        private static readonly Brush Yellow = Frozen("#F0B429");
        private static readonly Brush Orange = Frozen("#E67E22");
        private static readonly Brush Red = Frozen("#D64545");
        private static readonly Brush Blue = Frozen("#4098D7");
        private static readonly Brush Teal = Frozen("#38BEC9");
        private static readonly Brush Slate = Frozen("#829AB1");
        private static readonly Brush Gray = Frozen("#7B8794");
        private static readonly Brush Light = Frozen("#CBD2D9");
        // 진공도 (챔버 테두리, 압력 글자): 흰 바탕에서 읽히는 진한 색
        private static readonly Brush HighVacuumTeal = Frozen("#1098AD");
        private static readonly Brush LowVacuumAmber = Frozen("#F08C00");
        private static readonly Brush AtmosphereGray = Frozen("#868E96");
        #endregion

        #region Methods
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
        {
            OperationState state => state switch
            {
                OperationState.Running => Green,
                OperationState.Idle => Teal,
                OperationState.Homed or OperationState.Stopped or OperationState.Paused => Slate,
                OperationState.Homing or OperationState.SemiAuto => Blue,
                OperationState.Pausing or OperationState.Stopping => Yellow,
                OperationState.Aborting => Orange,
                _ => Gray                                   // None, Aborted
            },
            ValveState valve => valve switch
            {
                ValveState.Opened => Green,
                ValveState.Closed => Gray,
                ValveState.Opening or ValveState.Closing => Yellow,
                _ => Light
            },
            PumpState pump => pump switch
            {
                PumpState.Running => Green,
                PumpState.Stopped => Gray,
                PumpState.Starting or PumpState.Stopping => Yellow,
                _ => Light
            },
            VacuumLevel level => level switch
            {
                VacuumLevel.HighVacuum => HighVacuumTeal,
                VacuumLevel.LowVacuum => LowVacuumAmber,
                VacuumLevel.Atmosphere => AtmosphereGray,
                _ => Light                                  // 모름 (통신 전)
            },
            HeaterState heater => heater switch
            {
                HeaterState.AtTarget => Green,              // 표시등: 밸브·펌프와 같은 색 규칙
                HeaterState.Ramping => Yellow,
                HeaterState.Off => Gray,
                _ => Light
            },
            WaferState wafer => wafer switch
            {
                WaferState.Processing => Blue,
                WaferState.Processed => Green,
                WaferState.Aborted => Red,                  // 공정 중단: 다시 공정하지 않는 웨이퍼
                _ => Slate
            },
            LotState lot => lot switch
            {
                LotState.Running => Green,
                LotState.Loaded => Yellow,
                LotState.Completed => Blue,
                _ => Gray                                   // 카세트 없음
            },
            LotResult result => result == LotResult.Completed ? Green : Red,
            WaferResult result => result == WaferResult.Processed ? Green : Red,
            AlarmSeverity severity => severity switch
            {
                AlarmSeverity.Fatal => Red,
                AlarmSeverity.Alarm => Orange,
                _ => Yellow
            },
            OperationMode mode => mode == OperationMode.Auto ? Green : Yellow,
            bool flag => flag ? Green : Red,
            _ => Light
        };

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();

        private static Brush Frozen(string color)
        {
            SolidColorBrush brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }
        #endregion
    }

    // 자리 이름을 모식도에서의 방향(도)으로 바꾼다. 화면 오른쪽이 0도, 시계 방향으로 커진다.
    // 모식도의 배치(LL 아래, PM1 왼쪽 위, PM2 오른쪽 위)와 같은 표다
    public sealed class StationAngleConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
        {
            "PM1" => 210.0,
            "PM2" => 330.0,
            _ => 90.0                                       // LL (홈 방향)
        };

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    // 글자가 비어 있으면 그 줄을 접는다
    public sealed class EmptyToCollapsedConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            string.IsNullOrEmpty(value as string) ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    // 글자가 비어 있으면 false. 막힌 이유가 없을 때 빈 설명 풍선이 뜨지 않게 하는 데 쓴다
    public sealed class EmptyToFalseConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            !string.IsNullOrEmpty(value as string);

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
