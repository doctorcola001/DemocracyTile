using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace DemocracyCT.Models;

public sealed class ArrowStepViewModel : INotifyPropertyChanged
{
    private bool _isMatched;
    private bool _isError;

    public StratagemDirection Direction { get; }

    public double RotationAngle => Direction switch
    {
        StratagemDirection.Up => 0,
        StratagemDirection.Right => 90,
        StratagemDirection.Down => 180,
        StratagemDirection.Left => 270,
        _ => 0
    };

    public bool IsMatched
    {
        get => _isMatched;
        set
        {
            if (_isMatched != value)
            {
                _isMatched = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsError
    {
        get => _isError;
        set
        {
            if (_isError != value)
            {
                _isError = value;
                OnPropertyChanged();
            }
        }
    }

    public ArrowStepViewModel(StratagemDirection direction)
    {
        Direction = direction;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class StratagemRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public bool IsGroup { get; set; }
    public string? GroupId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string OriginalPath { get; set; } = string.Empty;
    public string VaultFileName { get; set; } = string.Empty;
    public bool UseHideMode { get; set; } = true;
    public int OriginalAttributes { get; set; }
    public bool HasDesktopPosition { get; set; }
    public int DesktopX { get; set; }
    public int DesktopY { get; set; }
    public int CooldownSeconds { get; set; }
    public List<StratagemDirection> Sequence { get; set; } = new();
}

public sealed class StratagemItemViewModel : INotifyPropertyChanged
{
    private bool _isCandidate = true;
    private bool _isActivated;
    private double _progress;
    private string _statusText = string.Empty;
    private string _deployTimeText = string.Empty;
    private ImageSource? _icon;
    private int _cooldownSeconds;
    private double _cooldownRemaining;
    private Geometry? _cooldownOverlayGeometry;
    private string _cooldownText = string.Empty;
    private int _lastTickSecond = -1;

    public string Id { get; }
    public bool IsGroup { get; }
    public string? GroupId { get; set; }
    public int MemberCount { get; set; }
    public bool IsChild => GroupId != null;
    public bool Expanded { get; set; }
    public string DisplayName { get; set; }
    public string OriginalPath { get; }
    public string VaultFileName { get; }
    public bool UseHideMode { get; }
    public int OriginalAttributes { get; }
    public bool HasDesktopPosition { get; }
    public int DesktopX { get; }
    public int DesktopY { get; }

    public int CooldownSeconds
    {
        get => _cooldownSeconds;
        set
        {
            int clamped = Math.Clamp(value, 0, 300);
            if (_cooldownSeconds != clamped)
            {
                _cooldownSeconds = clamped;
                OnPropertyChanged();
            }
        }
    }

    public bool IsOnCooldown => _cooldownRemaining > 0.01;

    public Geometry? CooldownOverlayGeometry
    {
        get => _cooldownOverlayGeometry;
        private set
        {
            _cooldownOverlayGeometry = value;
            OnPropertyChanged();
        }
    }

    public string CooldownText
    {
        get => _cooldownText;
        private set
        {
            if (_cooldownText != value)
            {
                _cooldownText = value;
                OnPropertyChanged();
            }
        }
    }

    public List<StratagemDirection> Sequence { get; private set; }
    public ObservableCollection<ArrowStepViewModel> Arrows { get; } = new();

    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            _icon = value;
            OnPropertyChanged();
        }
    }

    public bool IsCandidate
    {
        get => _isCandidate;
        set
        {
            if (_isCandidate != value)
            {
                _isCandidate = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsActivated
    {
        get => _isActivated;
        set
        {
            if (_isActivated != value)
            {
                _isActivated = value;
                OnPropertyChanged();
            }
        }
    }

    public double Progress
    {
        get => _progress;
        set
        {
            if (Math.Abs(_progress - value) > 0.0001)
            {
                _progress = value;
                OnPropertyChanged();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        set
        {
            if (_statusText != value)
            {
                _statusText = value;
                OnPropertyChanged();
            }
        }
    }

    public string DeployTimeText
    {
        get => _deployTimeText;
        set
        {
            if (_deployTimeText != value)
            {
                _deployTimeText = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasDeployTime));
            }
        }
    }

    public bool HasDeployTime => !string.IsNullOrEmpty(_deployTimeText);

    public StratagemItemViewModel(StratagemRecord record, ImageSource? icon)
    {
        Id = record.Id;
        IsGroup = record.IsGroup;
        GroupId = record.GroupId;
        DisplayName = record.DisplayName;
        OriginalPath = record.OriginalPath;
        VaultFileName = record.VaultFileName;
        UseHideMode = record.UseHideMode;
        OriginalAttributes = record.OriginalAttributes;
        HasDesktopPosition = record.HasDesktopPosition;
        DesktopX = record.DesktopX;
        DesktopY = record.DesktopY;
        _cooldownSeconds = Math.Clamp(record.CooldownSeconds, 0, 300);
        Sequence = new List<StratagemDirection>(record.Sequence);
        _icon = icon;
        RebuildArrows();
    }

    public void StartCooldown()
    {
        if (CooldownSeconds <= 0) return;
        _cooldownRemaining = CooldownSeconds;
        _lastTickSecond = int.MaxValue;
        UpdateCooldownVisual();
        OnPropertyChanged(nameof(IsOnCooldown));
    }

    public void ClearCooldown()
    {
        if (_cooldownRemaining <= 0) return;
        _cooldownRemaining = 0;
        _lastTickSecond = -1;
        CooldownOverlayGeometry = null;
        CooldownText = string.Empty;
        OnPropertyChanged(nameof(IsOnCooldown));
    }

    /// <summary>
    /// 推进冷却计时；当进入剩余 3、2、1 秒整点时返回 true 以触发弱音量机械提示音。
    /// </summary>
    public bool TickCooldown(double deltaSeconds)
    {
        if (_cooldownRemaining <= 0) return false;

        _cooldownRemaining = Math.Max(0, _cooldownRemaining - deltaSeconds);
        bool shouldPlayCountdownTick = false;

        if (_cooldownRemaining <= 0.01)
        {
            _cooldownRemaining = 0;
            _lastTickSecond = -1;
            CooldownOverlayGeometry = null;
            CooldownText = string.Empty;
            OnPropertyChanged(nameof(IsOnCooldown));
            return false;
        }

        int ceilSec = (int)Math.Ceiling(_cooldownRemaining);
        if (ceilSec <= 3 && ceilSec >= 1 && ceilSec < _lastTickSecond)
        {
            _lastTickSecond = ceilSec;
            shouldPlayCountdownTick = true;
        }

        UpdateCooldownVisual();
        return shouldPlayCountdownTick;
    }

    private void UpdateCooldownVisual()
    {
        if (_cooldownRemaining <= 0 || CooldownSeconds <= 0)
        {
            CooldownOverlayGeometry = null;
            CooldownText = string.Empty;
            return;
        }

        double ratio = Math.Clamp(_cooldownRemaining / CooldownSeconds, 0.0, 1.0);
        CooldownOverlayGeometry = BuildRadialWipeGeometry(ratio, size: 36.0);

        int ceilSec = (int)Math.Ceiling(_cooldownRemaining);
        CooldownText = ceilSec >= 60
            ? $"{ceilSec / 60}:{ceilSec % 60:D2}"
            : $"{ceilSec}s";
    }

    /// <summary>
    /// 构建从中心出发、随倒计时顺时针转圈擦除的灰色扇形几何（覆盖方形图标，配合 ClipToBounds 呈方形蒙层擦除效果）。
    /// </summary>
    private static Geometry BuildRadialWipeGeometry(double remainingRatio, double size)
    {
        if (remainingRatio >= 0.999)
        {
            var full = new RectangleGeometry(new System.Windows.Rect(0, 0, size, size));
            full.Freeze();
            return full;
        }

        double cx = size / 2.0;
        double cy = size / 2.0;
        double radius = size * 0.85; // 大于半对角线，确保完全覆盖四个角

        // 顺时针擦除：已擦除角度 = (1 - remainingRatio) * 360，从 12 点钟 (-90°) 开始顺时针推进
        double startAngleDeg = -90.0 + (1.0 - remainingRatio) * 360.0;
        double endAngleDeg = 270.0; // 回到 12 点钟
        double sweepDeg = remainingRatio * 360.0;

        double startRad = startAngleDeg * Math.PI / 180.0;
        double endRad = endAngleDeg * Math.PI / 180.0;

        var startPt = new System.Windows.Point(cx + radius * Math.Cos(startRad), cy + radius * Math.Sin(startRad));
        var endPt = new System.Windows.Point(cx + radius * Math.Cos(endRad), cy + radius * Math.Sin(endRad));

        var figure = new PathFigure { StartPoint = new System.Windows.Point(cx, cy), IsClosed = true };
        figure.Segments.Add(new LineSegment(startPt, true));
        figure.Segments.Add(new ArcSegment(
            endPt,
            new System.Windows.Size(radius, radius),
            0,
            isLargeArc: sweepDeg > 180.0,
            SweepDirection.Clockwise,
            true));

        var geom = new PathGeometry(new[] { figure });
        geom.Freeze();
        return geom;
    }

    public void UpdateSequence(List<StratagemDirection> newSequence)
    {
        Sequence = new List<StratagemDirection>(newSequence);
        RebuildArrows();
    }

    private void RebuildArrows()
    {
        Arrows.Clear();
        foreach (var dir in Sequence)
        {
            Arrows.Add(new ArrowStepViewModel(dir));
        }
    }

    public void UpdateMatchState(IReadOnlyList<StratagemDirection> inputBuffer, bool ctrlActive)
    {
        if (IsOnCooldown)
        {
            IsCandidate = false;
            Progress = 0.0;
            foreach (var arrow in Arrows)
            {
                arrow.IsMatched = false;
                arrow.IsError = false;
            }
            return;
        }

        if (!ctrlActive || inputBuffer.Count == 0)
        {
            IsCandidate = true;
            if (!IsActivated)
            {
                Progress = 0.0;
            }
            foreach (var arrow in Arrows)
            {
                arrow.IsMatched = IsActivated;
                arrow.IsError = false;
            }
            return;
        }

        bool matches = inputBuffer.Count <= Sequence.Count;
        if (matches)
        {
            for (int i = 0; i < inputBuffer.Count; i++)
            {
                if (Sequence[i] != inputBuffer[i])
                {
                    matches = false;
                    break;
                }
            }
        }

        IsCandidate = matches;
        Progress = matches && Sequence.Count > 0
            ? (double)inputBuffer.Count / Sequence.Count
            : 0.0;

        for (int i = 0; i < Arrows.Count; i++)
        {
            Arrows[i].IsMatched = matches && i < inputBuffer.Count;
            Arrows[i].IsError = false;
        }
    }

    public void FlashError()
    {
        Progress = 0.0;
        foreach (var arrow in Arrows)
        {
            arrow.IsError = true;
            arrow.IsMatched = false;
        }
    }

    public StratagemRecord ToRecord() => new()
    {
        Id = Id,
        IsGroup = IsGroup,
        GroupId = GroupId,
        DisplayName = DisplayName,
        OriginalPath = OriginalPath,
        VaultFileName = VaultFileName,
        UseHideMode = UseHideMode,
        OriginalAttributes = OriginalAttributes,
        HasDesktopPosition = HasDesktopPosition,
        DesktopX = DesktopX,
        DesktopY = DesktopY,
        CooldownSeconds = CooldownSeconds,
        Sequence = new List<StratagemDirection>(Sequence)
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
