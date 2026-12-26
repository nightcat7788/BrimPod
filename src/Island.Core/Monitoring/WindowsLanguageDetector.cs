using System;
using System.Runtime.InteropServices;

namespace Island.Core.Monitoring;

/// <summary>Windows ELS 离线语言识别。只取首选语言，系统未提供该服务时由调用方处理。</summary>
internal static class WindowsLanguageDetector
{
    // ElsSrvc.h: ELS_GUID_LANGUAGE_DETECTION
    private static readonly Guid LanguageDetection = new("CF7E00B1-909B-4D95-A8F4-611F7C377702");

    internal static string? Detect(string text)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(text)) return null;
        var guid = GCHandle.Alloc(LanguageDetection, GCHandleType.Pinned);
        try
        {
            var options = new EnumOptions
            {
                Size = Marshal.SizeOf<EnumOptions>(),
                Guid = guid.AddrOfPinnedObject(),
                Flags = 2, // OFFLINE_SERVICES
            };
            if (MappingGetServices(ref options, out var services, out uint count) != 0 || services == 0)
                return null;
            try { return count > 0 ? Recognize(services, text) : null; }
            finally { MappingFreeServices(services); }
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
        finally { guid.Free(); }
    }

    private static string? Recognize(nint service, string text)
    {
        // ELS 在释放属性包前可能继续引用输入文本。
        var input = GCHandle.Alloc(text, GCHandleType.Pinned);
        try
        {
            var bag = new PropertyBag { Size = Marshal.SizeOf<PropertyBag>() };
            if (MappingRecognizeText(service, input.AddrOfPinnedObject(), text.Length, 0, 0, ref bag) != 0)
                return null;
            try
            {
                if (bag.Count == 0 || bag.Ranges == 0) return null;
                var range = Marshal.PtrToStructure<DataRange>(bag.Ranges);
                if (range.Data == 0 || range.Bytes < 6) return null;
                string tag = Marshal.PtrToStringUni(range.Data, 3)!;
                if (tag[2] is not ('-' or '\0') || !char.IsAsciiLetter(tag[0]) || !char.IsAsciiLetter(tag[1])) return null;
                return tag[..2].ToLowerInvariant();
            }
            finally { MappingFreePropertyBag(ref bag); }
        }
        finally { input.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumOptions
    {
        public nint Size, Category, InputLanguage, OutputLanguage, InputScript, OutputScript, InputType, OutputType, Guid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyBag
    {
        public nint Size, Ranges;
        public uint Count;
        public nint ServiceData;
        public uint ServiceSize;
        public nint CallerData;
        public uint CallerSize;
        public nint Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataRange
    {
        public uint Start, End;
        public nint Description;
        public uint DescriptionLength;
        public nint Data;
        public uint Bytes;
    }

    [DllImport("elscore.dll")]
    private static extern int MappingGetServices(ref EnumOptions options, out nint services, out uint count);
    [DllImport("elscore.dll")]
    private static extern int MappingFreeServices(nint services);
    [DllImport("elscore.dll")]
    private static extern int MappingRecognizeText(nint service, nint text, int length, int index, nint options, ref PropertyBag bag);
    [DllImport("elscore.dll")]
    private static extern int MappingFreePropertyBag(ref PropertyBag bag);
}
