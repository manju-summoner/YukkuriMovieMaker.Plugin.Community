using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using YukkuriMovieMaker.Commons;

namespace YukkuriMovieMaker.Plugin.Community.Voice.IrodoriTTS.EmojiPalette;

/// <summary>
/// 漢字を含む文字列の読みを、Microsoft IME の IFELanguage で取る（タグを 50 音順に並べるため）。
/// Windows.Globalization.JapanesePhoneticAnalyzer は、.NET のプロセスからは 0x80040111（CLASS_E_CLASSNOTAVAILABLE）で作れなかったので使わない
/// </summary>
internal static class JapaneseReading
{
    [ComImport, Guid("019F7152-E6DB-11d0-83C3-00C04FDDB82E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFELanguage
    {
        void Open();
        void Close();
        void GetJMorphResult(uint dwRequest, uint dwCMode, int cwchInput, [MarshalAs(UnmanagedType.LPWStr)] string pwchInput, IntPtr pfCInfo, out IntPtr ppResult);
        void GetConversionModeCaps(out uint pdwCaps);
        void GetPhonetic([MarshalAs(UnmanagedType.BStr)] string str, int start, int length, [MarshalAs(UnmanagedType.BStr)] out string result);
    }

    static readonly Dictionary<string, string> cache = [];
    static bool isUnavailable;

    static bool ContainsKanji(string text) => text.Any(c => c is (>= '一' and <= '鿿') or (>= '㐀' and <= '䶿') or '々');

    /// <summary>
    /// 読みを返す関数を作る。<paramref name="texts"/> の読みはここでまとめて取る（IME を開くのは1回だけにする）。
    /// 読みを取れない文字列は、そのまま返す
    /// </summary>
    public static Func<string, string> Create(IEnumerable<string> texts)
    {
        var missing = texts.Where(t => ContainsKanji(t) && !cache.ContainsKey(t)).Distinct().ToList();
        if (missing.Count > 0 && !isUnavailable)
            Fill(missing);
        return text => cache.TryGetValue(text, out var reading) ? reading : text;
    }

    static void Fill(List<string> texts)
    {
        // IME の COM オブジェクトは STA のスレッドでしか IFELanguage を返さない
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            return;

        IFELanguage? language = null;
        try
        {
            var type = Type.GetTypeFromProgID("MSIME.Japan", true)!;
            language = (IFELanguage)Activator.CreateInstance(type)!;
            language.Open();
        }
        catch (Exception ex)
        {
            // 日本語の IME が入っていない環境では作れない。以降は試さず、表示名をそのまま比べる
            isUnavailable = true;
            Log.Default.Write("Irodori-TTS tag palette: Japanese IME is not available for sorting by reading", ex);
            if (language is not null)
                Marshal.ReleaseComObject(language);
            return;
        }

        try
        {
            foreach (var text in texts)
            {
                try
                {
                    language.GetPhonetic(text, 1, -1, out var reading);
                    // 長すぎる文字列では空が返る
                    cache[text] = string.IsNullOrEmpty(reading) ? text : reading;
                }
                catch (COMException ex)
                {
                    cache[text] = text;
                    Log.Default.Write("Irodori-TTS tag palette: failed to get the reading of a label", ex);
                }
            }
        }
        finally
        {
            language.Close();
            Marshal.ReleaseComObject(language);
        }
    }
}
