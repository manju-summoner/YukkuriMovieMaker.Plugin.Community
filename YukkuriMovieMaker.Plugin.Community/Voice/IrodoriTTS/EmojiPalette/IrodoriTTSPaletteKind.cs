using System.IO;

namespace YukkuriMovieMaker.Plugin.Community.Voice.IrodoriTTS.EmojiPalette;

/// <summary>パレットのタブ。値はタブの並び順（TabControl.SelectedIndex）と同じ</summary>
internal enum IrodoriTTSPaletteKind
{
    /// <summary>v5 以降のタグ</summary>
    Tag = 0,
    /// <summary>v4 以前の絵文字</summary>
    Emoji = 1,
}

internal static class IrodoriTTSPaletteSelector
{
    /// <summary>
    /// パレットを開いたときに最初に出すタブを決める。
    /// パレットを開く時点ではサーバーが動いていないことがあるので、問い合わせずに分かる手がかりから順に使う。
    /// gradio_app.py の隣に VoiceDesign 用のアプリが無ければ v5（VoiceDesign に TTS のサーバーを使う判定と同じ）、
    /// あれば v4 以前。パスが無い・誤っているときは前回合成したときに判別した世代、それも無ければ前回選んだタブ
    /// </summary>
    public static IrodoriTTSPaletteKind ResolveInitialKind(
        string gradioAppPath,
        IrodoriTTSApiFormat? lastDetectedFormat,
        IrodoriTTSPaletteKind lastSelected)
    {
        if (!string.IsNullOrEmpty(gradioAppPath) && File.Exists(gradioAppPath))
        {
            return IrodoriTTSGradioServer.UsesTTSAppForVoiceDesign(gradioAppPath)
                ? IrodoriTTSPaletteKind.Tag
                : IrodoriTTSPaletteKind.Emoji;
        }
        if (lastDetectedFormat is { } format)
            return format is IrodoriTTSApiFormat.V5 ? IrodoriTTSPaletteKind.Tag : IrodoriTTSPaletteKind.Emoji;
        return lastSelected;
    }
}
