namespace LogReader.Infrastructure.Services;

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using LogReader.Core.Models;

internal readonly record struct FileHandleSnapshot(
    FileGenerationToken GenerationToken,
    long Length,
    DateTime LastWriteTimeUtc);

internal static class FileGenerationTokenProvider
{
    public static FileGenerationToken Capture(FileStream stream) => Capture(stream, out _);

    // UI reads allow partial evidence. Fall back to independent probes if the handle
    // cannot supply all three fields, never treating an unknown identity as an empty file.
    public static FileHandleSnapshot? TryCaptureSnapshot(FileStream stream)
    {
        try
        {
            var token = CaptureWithMetadata(stream, out var length, out var lastWriteUtc);
            return token.IsKnown ? new FileHandleSnapshot(token, length, lastWriteUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    public static FileGenerationToken CaptureWithMetadata(FileStream stream, out long length, out DateTime lastWriteUtc)
    {
        var token = Capture(stream, out var information);
        if (!token.IsKnown)
        {
            length = 0;
            lastWriteUtc = default;
            return token;
        }

        length = ((long)information.FileSizeHigh << 32) | information.FileSizeLow;
        var fileTime = ((long)information.LastWriteTime.HighDateTime << 32) | information.LastWriteTime.LowDateTime;
        try
        {
            lastWriteUtc = DateTime.FromFileTimeUtc(fileTime);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new IOException("Invalid last-write time in file information.", ex);
        }
        return token;
    }

    private static FileGenerationToken Capture(FileStream stream, out ByHandleFileInformation information)
    {
        ArgumentNullException.ThrowIfNull(stream);
        information = default;

        if (!OperatingSystem.IsWindows() ||
            !GetFileInformationByHandle(stream.SafeFileHandle, out information))
        {
            return FileGenerationToken.Unknown;
        }

        var fileId = ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow;
        return FileGenerationToken.Create(information.VolumeSerialNumber, fileId);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle fileHandle,
        out ByHandleFileInformation fileInformation);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FileTime CreationTime;
        public FileTime LastAccessTime;
        public FileTime LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }
}
