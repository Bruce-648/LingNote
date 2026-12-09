using System.Runtime.InteropServices;

namespace LingNote;

internal static class ChineseCaptionText
{
    private const uint MapSimplifiedChinese=0x02000000;

    internal static string Simplify(string text)
    {
        if(text.Length==0) return text;
        int length=LCMapStringEx("zh-CN",MapSimplifiedChinese,text,text.Length,null,0,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero);
        if(length==0) return text;
        var output=new char[length];
        int written=LCMapStringEx("zh-CN",MapSimplifiedChinese,text,text.Length,output,length,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero);
        // Windows returns a character count for this explicit-length call without appending a terminator.
        return written==0?text:new string(output,0,written);
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int LCMapStringEx(string localeName,uint flags,string source,int sourceLength,
        [Out,MarshalAs(UnmanagedType.LPArray,ArraySubType=UnmanagedType.U2,SizeParamIndex=5)] char[]? destination,
        int destinationLength,IntPtr version,IntPtr reserved,IntPtr sortHandle);
}
