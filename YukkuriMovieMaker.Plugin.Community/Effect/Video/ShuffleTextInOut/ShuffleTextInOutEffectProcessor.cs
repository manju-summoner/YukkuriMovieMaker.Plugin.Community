using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Settings;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Community.Effect.Video.ShuffleTextInOut.ShffleTextInOut_Enum;
using MathNet.Numerics.Random;

namespace YukkuriMovieMaker.Plugin.Community.Effect.Video.ShuffleTextInOut
{
    internal class ShuffleTextInOutEffectProcessor : IVideoEffectProcessor
    {
        readonly DisposeCollector disposer = new ();
        ID2D1CommandList? commandList;
        ID2D1Image? input;
        readonly IDWriteFactory7 factory;
        readonly AffineTransform2D wrap;
        readonly private IGraphicsDevicesAndContext devices;
        readonly ShuffleTextInOutEffect item;
        bool disposed;

        public ID2D1Image Output { get; }

        public ShuffleTextInOutEffectProcessor(IGraphicsDevicesAndContext devices, ShuffleTextInOutEffect item)
        {
            this.devices = devices;
            this.item = item;

            factory = DWrite.DWriteCreateFactory<IDWriteFactory7>();
            disposer.Collect(factory);

            wrap = new AffineTransform2D(devices.DeviceContext);
            disposer.Collect(wrap);

            Output = wrap.Output;
            disposer.Collect(Output);
        }

        public DrawDescription Update(EffectDescription effectDescription)
        {
            var frame = effectDescription.ItemPosition.Frame;
            var length = effectDescription.ItemDuration.Frame;
            var fps = effectDescription.FPS;

            var textIndex = effectDescription.InputIndex;
            var textCount = effectDescription.InputCount;

            bool enter = true, exit = true;

            if (item.Enum_DisplayMode == DisplayMode.Nomal)
            {
                enter = item.EffectEnter && item.T >= (double)frame / fps;
                exit = item.EffectExit && (double)length / fps - item.T <= (double)frame / fps;
            }

            if (item.Enum_DisplayMode == DisplayMode.Order)
            {
                if (item.Back)
                {
                    var t = Math.Max(item.T - item.DisplayStartTime, 0) / textCount;
                    enter = item.EffectEnter && item.DisplayStartTime + t * (textCount - textIndex) >= (double)frame / fps;
                    exit = item.EffectExit && (double)length / fps - item.DisplayStartTime - t * textIndex <= (double)frame / fps;
                }
                else
                {
                    var t = Math.Max(item.T - item.DisplayStartTime, 0) / textCount;
                    enter = item.EffectEnter && item.DisplayStartTime + t * textIndex >= (double)frame / fps;
                    exit = item.EffectExit && (double)length / fps - item.DisplayStartTime - t * (textCount - textIndex) <= (double)frame / fps;
                }

            }

            if (enter || exit)
            {
                var font =
                    FontSettings.Default.SystemFonts.Concat(FontSettings.Default.CustomFonts)
                    .Where(f => f.FontName == item.Font)
                    .DefaultIfEmpty(new Font())
                    .First();
                var fontSize = (float)item.FontSize.GetValue(frame, length, fps);
                var fontWeight = (Vortice.DirectWrite.FontWeight)((item.Bold && font.CanonicalFontWeight < Settings.FontWeight.Bold) ? Settings.FontWeight.Bold : font.CanonicalFontWeight);
                var fontStyle = (Vortice.DirectWrite.FontStyle)(item.Italic ? Settings.FontStyle.Italic : font.CanonicalFontStyle);

                using var textFormat = factory.CreateTextFormat(font.CanonicalFontName, fontWeight, fontStyle, (Vortice.DirectWrite.FontStretch)font.CanonicalFontStretch, fontSize);

                //文字ごとに分割されたテキストは、文字の送り幅の中央・打ち消し線の高さが原点になっているので、それに合わせる
                var typeface = new System.Windows.Media.Typeface(
                    new System.Windows.Media.FontFamily(font.CanonicalFontName),
                    fontStyle == Vortice.DirectWrite.FontStyle.Normal ? System.Windows.FontStyles.Normal : System.Windows.FontStyles.Italic,
                    System.Windows.FontWeight.FromOpenTypeWeight((int)fontWeight),
                    System.Windows.FontStretch.FromOpenTypeStretch((int)font.CanonicalFontStretch));
                textFormat.WordWrapping = WordWrapping.NoWrap;
                textFormat.TextAlignment = TextAlignment.Center;
                textFormat.SetLineSpacing(LineSpacingMethod.Uniform, fontSize, (float)typeface.StrikethroughPosition * fontSize);

                var color = item.Color;
                var R = color.R / 255f;
                var G = color.G / 255f;
                var B = color.B / 255f;
                var A = color.A / 255f;
                using var brush = devices.DeviceContext.CreateSolidColorBrush(new Color(R, G, B, A), null);

                var text = "";
                var interval = item.Interval.GetValue(frame, length, fps) * fps;

                int section;
                if ((int)interval == 0)
                    section = frame;
                else
                    section = frame / (int)interval;
                int num = (item.Delay ? ((section + textIndex) * (section + textIndex)) + textIndex : section * section);

                if (Enum.TryParse<CharType>(item.Enum_Mode.ToString(), out var textType))
                {
                    text = RandomText.Generate(textType, new MersenneTwister(num), item);
                }
                else
                {
                    text = "?";
                }



                if (commandList != null)
                    disposer.RemoveAndDispose(ref commandList);

                var dc = devices.DeviceContext;
                commandList = dc.CreateCommandList();
                disposer.Collect(commandList);
                dc.Target = commandList;
                dc.BeginDraw();
                dc.Clear(null);
                dc.DrawText(text, textFormat, new Rect(0, 0, 0, 0), brush, DrawTextOptions.NoSnap);
                dc.EndDraw();
                dc.Target = null;
                commandList.Close();
                wrap.SetInput(0, commandList, true);
            }
            else
            {
                if (commandList != null)
                    disposer.RemoveAndDispose(ref commandList);
                wrap.SetInput(0, input, true);
            }

            return effectDescription.DrawDescription;
        }

        public void ClearInput()
        {
        }

        public void SetInput(ID2D1Image? input)
        {
            this.input = input;
        }

        public void Dispose()
        {
            // Dispose が二重に呼ばれると、初回で disposer により wrap が解放され
            // NativePointer が無効になった状態で SetInput を呼び、ゼロ番地参照→NRE で落ちる。
            // 多重 Dispose に備えてガードする。
            if (disposed)
                return;
            disposed = true;
            wrap?.SetInput(0, null, true);
            disposer.Dispose();
        }
    }
}
