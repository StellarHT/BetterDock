namespace Dock2.Models;

/// <summary>一个可被 Dock 管理的顶层窗口。</summary>
public sealed class AppWindowInfo
{
    public IntPtr Handle { get; init; }
    public string Title { get; init; } = string.Empty;
    public uint ProcessId { get; init; }
    public string ClassName { get; init; } = string.Empty;
    public string? ProcessPath { get; init; }
    public string ProcessName { get; init; } = string.Empty;
}
