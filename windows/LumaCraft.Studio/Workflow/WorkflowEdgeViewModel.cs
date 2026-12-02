using LumaCraft.Studio.MVVM;

namespace LumaCraft.Studio.Workflow;

/// <summary>画布上的一条有向边（图像从 From 流向 To）。</summary>
public sealed class WorkflowEdgeViewModel
{
    public WorkflowEdgeViewModel(string from, string to)
    {
        From = from;
        To = to;
    }

    public string From { get; }

    public string To { get; }

    /// <summary>画布选中状态（纯 UI，不写入工作流 JSON）。</summary>
    public bool IsSelected { get; internal set; }
}

/// <summary>
/// 拖拽中的连线。X/Y 为世界坐标终点；IsInvalid 为 true 时画布用红色虚线并停止吸附。
/// </summary>
public sealed class PendingConnection : ObservableObject
{
    private double _x;
    private double _y;
    private bool _isInvalid;
    private bool _isSnapped;

    public PendingConnection(string fromId, double x, double y)
    {
        FromId = fromId;
        _x = x;
        _y = y;
    }

    public string FromId { get; }

    public double X
    {
        get => _x;
        set => SetProperty(ref _x, value);
    }

    public double Y
    {
        get => _y;
        set => SetProperty(ref _y, value);
    }

    public bool IsInvalid
    {
        get => _isInvalid;
        set => SetProperty(ref _isInvalid, value);
    }

    /// <summary>是否吸附到目标节点的输入端口（视觉提示）。</summary>
    public bool IsSnapped
    {
        get => _isSnapped;
        set => SetProperty(ref _isSnapped, value);
    }
}
