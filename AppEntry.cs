using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace WindowDock;

public class AppEntry : INotifyPropertyChanged
{
    public IntPtr Hwnd { get; set; }
    public string Title { get; set; } = string.Empty;
    public ImageSource? Icon { get; set; }
    public uint ProcessId { get; set; }

    private bool _isHighlighted;
    public bool IsHighlighted
    {
        get => _isHighlighted;
        set { _isHighlighted = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
