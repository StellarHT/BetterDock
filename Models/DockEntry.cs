using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace Dock2.Models;

/// <summary>Dock 上的一个图标：可能来自固定项，也可能来自正在运行的应用（二者已合并）。</summary>
public sealed class DockEntry : INotifyPropertyChanged
{
    private ImageSource? _iconSource;
    private bool _isActive;

    public string Key { get; init; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? ExePath { get; set; }
    public string? Arguments { get; set; }
    public bool IsPinned { get; set; }
    public string? ExeName { get; set; }

    public ObservableCollection<AppWindowInfo> Windows { get; } = new();

    public ImageSource? IconSource
    {
        get => _iconSource;
        set
        {
            if (!ReferenceEquals(_iconSource, value))
            {
                _iconSource = value;
                Raise();
            }
        }
    }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            Raise();
            Raise(nameof(IndicatorOpacity));
            Raise(nameof(IndicatorWidth));
        }
    }

    public bool IsRunning => Windows.Count > 0;

    public double IndicatorOpacity => !IsRunning ? 0d : IsActive ? 1d : 0.45d;

    public double IndicatorWidth => IsActive ? 20d : 12d;

    public void NotifyWindowsChanged()
    {
        Raise(nameof(IsRunning));
        Raise(nameof(IndicatorOpacity));
        Raise(nameof(IndicatorWidth));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
