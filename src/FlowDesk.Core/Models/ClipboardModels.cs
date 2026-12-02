namespace FlowDesk.Core.Models;

public enum ClipboardDataType
{
    None = 0,
    Text = 1,
    ImagePng = 2,
    FileList = 3
}

public sealed record ClipboardOffer(
    Guid OfferId,
    Guid OriginDeviceId,
    ClipboardDataType DataType,
    string ContentHashSha256,
    long EstimatedBytes,
    string[] FileNames,
    long[] FileSizes);

public sealed record FileTransferProgress(
    Guid TransferId,
    string FileName,
    long BytesTransferred,
    long TotalBytes,
    bool IsIncoming,
    bool IsCompleted,
    string? SavedPath,
    string? Error);
