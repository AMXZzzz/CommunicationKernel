using System.Threading;

namespace CommunicationKernel.UI.Wpf.ViewModels;

/// <summary>变量表的一行待写值和最近一次提交结果，独立于轮询值及筛选后的行控件。</summary>
public sealed class VariableWriteState : ViewModelBase
{
    private string _draft = "";
    private string _message = "";
    private string _kind = "";
    private int _writing;

    public string Draft { get => _draft; set => SetField(ref _draft, value); }
    public bool CanSubmit => Volatile.Read(ref _writing) == 0;
    public string Message { get => _message; private set => SetField(ref _message, value); }
    public string Kind { get => _kind; private set => SetField(ref _kind, value); }

    internal bool TryBegin()
    {
        if (Interlocked.CompareExchange(ref _writing, 1, 0) != 0) return false;
        Kind = "pending";
        Message = "写入中…";
        OnPropertyChanged(nameof(CanSubmit));
        return true;
    }

    internal void Complete(string kind, string message)
    {
        Kind = kind;
        Message = message;
        Interlocked.Exchange(ref _writing, 0);
        OnPropertyChanged(nameof(CanSubmit));
    }
}
