using System;
using System.Windows.Media.Imaging;

namespace YukkuriMovieMaker.Plugin.Community.Voice.IrodoriTTS.EmojiPalette;

internal record EmojiItem(string Emoji, string Description, string ImageFileName)
{
    // 絵文字の一覧は静的に共有し、一覧を最初に読んだスレッドとは別のスレッドのビューからも表示されるため、凍結してスレッドに依存しないようにする
    public BitmapImage Image { get; } = CreateImage(ImageFileName);

    static BitmapImage CreateImage(string imageFileName)
    {
        var image = new BitmapImage(new Uri($"pack://application:,,,/YukkuriMovieMaker.Plugin.Community;component/Voice/IrodoriTTS/EmojiPalette/Emoji/{imageFileName}", UriKind.Absolute));
        image.Freeze();
        return image;
    }
}
