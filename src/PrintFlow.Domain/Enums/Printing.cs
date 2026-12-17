namespace PrintFlow.Domain.Enums;

public enum ColorMode
{
    Bw, Color
}
public enum Sides
{
    OneSided, TwoSidedLongEdge, TwoSidedShortEdge
}
public enum Orientation
{
    Auto, Portrait, Landscape
}
public enum PrinterState
{
    Idle, Running, Paused, NeedsAttention, Offline
}
public enum Scaling
{
    Fit, ActualSize
}
public enum PageOrder
{
    Normal, Reverse
}
public enum RecoveryAction
{
    MarkDone, ReprintFull, ReprintFromPage, MoveToPrinter
}
