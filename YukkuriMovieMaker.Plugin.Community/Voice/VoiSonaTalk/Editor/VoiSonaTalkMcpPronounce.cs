using Newtonsoft.Json.Linq;
using System.Numerics;
using System.Xml;
using System.Xml.Linq;

namespace YukkuriMovieMaker.Plugin.Community.Voice.VoiSonaTalk.Editor
{
    /// <summary>
    /// MCP サーバーで、VoiSona Talk の発音の詳細（TSML と音素ごとの長さ）を JSON で読み書きする。
    /// </summary>
    /// <remarks>
    /// 抑揚の編集と同じく、TSML で変えられるのはアクセント（hl）と単語の結合（chain）だけ。
    /// VoiSona Talk は pronunciation で音声を作るが、返す音素は phoneme 属性から作るので、読みを変えると音素と長さの数が食い違い、口パクを作れなくなる。
    /// </remarks>
    internal static class VoiSonaTalkMcpPronounce
    {
        public const string Kind = "voisona_talk_pronounce";

        //VoiSona Talk はこの範囲の外の長さを渡すと音声を作れない。エディターの上限も同じ
        const double MaxLength = 10;

        public const string Format =
            "An object {\"tsml\": the analyzed text of the line in TSML, \"phonemes\": [{\"phoneme\", \"length\", \"fixed\"}, ...]}. When setting, either key can be omitted to leave it unchanged. "
            + "TSML is XML such as <tsml><acoustic_phrase><word chain=\"0\" hl=\"lhhhh\" original=\"こんにちは\" phoneme=\"k,o|N|n,i|ch,i|w,a\" pos=\"感動詞\" pronunciation=\"コンニチワ\">こんにちは</word></acoustic_phrase></tsml>. "
            + "Only two attributes of each word can be changed: 'hl' is the pitch of each mora of 'pronunciation' in order ('h' high, 'l' low; keep the number of characters), "
            + "and 'chain' is \"1\" to join the word to the previous word as one accent unit, or \"0\" to separate it (the first word of an acoustic_phrase and a word without 'pronunciation' cannot be joined). "
            + "Everything else (the elements, their order, the texts, and the other attributes such as 'pronunciation' and 'phoneme') must stay the same; to change the reading, change 'Serif' or 'Hatsuon' instead. "
            + "'phonemes' are the phonemes of the generated voice in order, including 'sil' for silence. 'length' is the duration in seconds, and 'fixed' is whether the length is pinned: "
            + "set 'fixed' to true with a 'length' from 0 to 10 to pin it, or to false to let the engine decide the length. "
            + "For a phoneme with 'fixed' false, keep the 'length' that get_item returned or omit it. "
            + "Send all the phonemes with the same 'phoneme' in the same order. Sending the value from get_item back unchanged changes nothing. "
            + "The engine may adjust a pinned length. Changing the line or the voice changes the phonemes, so call get_item again before setting the lengths.";

        public static JToken Get(VoiSonaTalkVoicePronounce pronounce) => new JObject
        {
            ["tsml"] = pronounce.TSML is { } tsml ? tsml : JValue.CreateNull(),
            ["phonemes"] = new JArray((pronounce.Phonemes ?? []).Select((phoneme, i) =>
            {
                var requested = GetRequested(pronounce, i);
                return new JObject
                {
                    ["phoneme"] = phoneme,
                    ["length"] = requested ?? GetActual(pronounce, i),
                    ["fixed"] = requested is not null,
                };
            })),
        };

        /// <summary>
        /// 送られた値を検証し、発音の詳細を書き換える処理を返す。
        /// </summary>
        /// <exception cref="ArgumentException">値の形が違うときや、TSML でアクセントと結合のほかを変えたとき、音素の並びが今と違うとき。</exception>
        public static Action Parse(VoiSonaTalkVoicePronounce pronounce, JToken value)
        {
            if (value is not JObject json)
                throw new ArgumentException("The value must be an object {\"tsml\": \"<tsml>...</tsml>\", \"phonemes\": [{\"phoneme\", \"length\", \"fixed\"}, ...]}.");
            if (json.Properties().FirstOrDefault(x => x.Name is not ("tsml" or "phonemes")) is { } unknown)
                throw new ArgumentException($"The value has an unknown key '{unknown.Name}'. It has only 'tsml' and 'phonemes'.");

            var tsml = json.TryGetValue("tsml", out var tsmlToken) ? ParseTsml(pronounce.TSML, tsmlToken) : null;
            var requested = json.TryGetValue("phonemes", out var phonemesToken) ? ParsePhonemes(pronounce, phonemesToken) : null;
            return () =>
            {
                //何度呼ばれても同じ結果になるように、また今と同じ値で音声を作り直させないように、変わるものだけを書く
                if (tsml is not null && tsml != pronounce.TSML)
                    pronounce.TSML = tsml;
                if (requested is not null && !GetRequestedOrAuto(pronounce).SequenceEqual(requested))
                    pronounce.RequestedPhonemeDurations = [.. requested];
            };
        }

        /// <returns>書き換える TSML。今と同じ内容なら null。</returns>
        static string? ParseTsml(string? current, JToken token)
        {
            if (token.Type is JTokenType.Null && current is null)
                return null;
            if (token.Type is not JTokenType.String)
                throw new ArgumentException("'tsml' must be a string of the TSML, such as the one get_item returns.");
            if (current is null)
                throw new ArgumentException("The voice has no TSML yet. Set 'tsml' after the voice is generated and get_item returns it.");

            XElement sent;
            try
            {
                sent = XDocument.Parse((string)token!).Root!;
            }
            catch (XmlException ex)
            {
                throw new ArgumentException($"'tsml' is not valid XML: {ex.Message}");
            }
            if (sent.Name != "tsml")
                throw new ArgumentException($"'tsml' must have the root element <tsml>, but it has <{sent.Name}>.");

            //送られた XML をそのまま保存せず、今の TSML に hl と chain だけを写す。属性の順番や書式の違い、コメントで音声を作り直させないため
            var root = XDocument.Parse(current).Root!;
            return CompareElement(root, sent, root.Name.LocalName) ? root.ToString(SaveOptions.DisableFormatting) : null;
        }

        /// <summary>
        /// 送られた要素がアクセントと結合のほかは今と同じかを確かめ、変わった hl と chain を今の要素に写す。
        /// </summary>
        /// <returns>hl か chain を変えたか。</returns>
        static bool CompareElement(XElement current, XElement sent, string path)
        {
            var isWord = current.Name == "word";
            var name = isWord ? $"the word \"{current.Value}\" ({path})" : path;
            var attributeNames = current.Attributes().Concat(sent.Attributes()).Select(x => x.Name).Distinct();
            foreach (var attributeName in attributeNames)
            {
                if (isWord && (attributeName == "hl" || attributeName == "chain"))
                    continue;
                var currentValue = (string?)current.Attribute(attributeName);
                if (currentValue != (string?)sent.Attribute(attributeName))
                    throw new ArgumentException(
                        (currentValue is null ? $"'{attributeName}' must not be added to {name}." : $"'{attributeName}' of {name} must stay \"{currentValue}\".")
                        + " Only 'hl' and 'chain' of each word can be changed. To change the reading, change 'Serif' or 'Hatsuon' instead.");
            }
            var changed = false;
            if (isWord)
            {
                //chain の検証は今の要素の属性を見るので、先に hl を写してもよい
                changed |= CompareHl(current, sent, name);
                changed |= CompareChain(current, sent, name);
            }

            var currentNodes = GetNodes(current);
            var sentNodes = GetNodes(sent);
            if (!currentNodes.Select(GetKind).SequenceEqual(sentNodes.Select(GetKind)))
                throw new ArgumentException($"The children of {name} must stay the same as now ({string.Join(", ", currentNodes.Select(x => x is XElement element ? element.Name.ToString() : "text"))}). Only 'hl' and 'chain' of each word can be changed.");
            for (var i = 0; i < currentNodes.Length; i++)
            {
                if (currentNodes[i] is XElement currentChild)
                {
                    var index = currentChild.ElementsBeforeSelf(currentChild.Name).Count() + 1;
                    changed |= CompareElement(currentChild, (XElement)sentNodes[i], $"{path}/{currentChild.Name.LocalName}[{index}]");
                }
                else if (((XText)currentNodes[i]).Value != ((XText)sentNodes[i]).Value)
                {
                    throw new ArgumentException($"The text of {name} must stay \"{((XText)currentNodes[i]).Value}\". To change the reading, change 'Serif' or 'Hatsuon' instead.");
                }
            }
            return changed;
        }

        static XNode[] GetNodes(XElement element) => [.. element.Nodes().Where(x => x is XElement or XText)];

        //名前空間の違う要素は、エディターが word や acoustic_phrase として拾わないので、名前空間も含めて比べる
        //text という名前の要素と取り違えないように、文字は要素の名前に使えない "#text" で表す
        static string GetKind(XNode node) => node is XElement element ? element.Name.ToString() : "#text";

        static bool CompareHl(XElement current, XElement sent, string name)
        {
            var currentHl = (string?)current.Attribute("hl");
            var sentHl = (string?)sent.Attribute("hl");
            if (sentHl == currentHl)
                return false;
            if (currentHl is null)
                throw new ArgumentException($"'hl' must not be added to {name}, which has no accent.");
            if (sentHl is null || sentHl.Length != currentHl.Length || sentHl.Any(x => x is not ('h' or 'l')))
                throw new ArgumentException($"'hl' of {name} must have {currentHl.Length} characters, one per mora as now, each 'h' (high) or 'l' (low).");
            current.SetAttributeValue("hl", sentHl);
            return true;
        }

        static bool CompareChain(XElement current, XElement sent, string name)
        {
            var currentChain = (string?)current.Attribute("chain");
            var sentChain = (string?)sent.Attribute("chain");
            if (sentChain == currentChain)
                return false;
            if (sentChain is not ("0" or "1"))
                throw new ArgumentException($"'chain' of {name} must be \"0\" or \"1\".");
            //エディターと同じく、アクセント句の先頭の単語と、読みの無い単語（記号など）は結合させない
            if (sentChain is "1" && !current.ElementsBeforeSelf("word").Any())
                throw new ArgumentException($"{name} is the first word of its acoustic_phrase, so it cannot be joined to the previous word ('chain' must be \"0\").");
            if (sentChain is "1" && string.IsNullOrEmpty((string?)current.Attribute("pronunciation")))
                throw new ArgumentException($"{name} has no 'pronunciation', so it cannot be joined to the previous word ('chain' must be \"0\").");
            current.SetAttributeValue("chain", sentChain);
            return true;
        }

        /// <returns>音素ごとの指定した長さ。自動は -1。</returns>
        static double[] ParsePhonemes(VoiSonaTalkVoicePronounce pronounce, JToken token)
        {
            if (token is not JArray array)
                throw new ArgumentException("'phonemes' must be an array of {\"phoneme\", \"length\", \"fixed\"}, one per phoneme of the voice in order.");
            var phonemes = pronounce.Phonemes ?? [];
            if (array.Count != phonemes.Length)
            {
                throw new ArgumentException(phonemes.Length is 0
                    ? "The voice has no phonemes yet. Set 'phonemes' after the voice is generated and get_item returns them."
                    : $"The voice has {phonemes.Length} phonemes ({string.Join(",", phonemes)}), but {array.Count} were given. Call get_item and send all the phonemes.");
            }

            var result = new double[array.Count];
            for (var i = 0; i < array.Count; i++)
            {
                if (array[i] is not JObject element)
                    throw new ArgumentException($"Phoneme [{i}] must be an object {{\"phoneme\", \"length\", \"fixed\"}}.");
                if (element.Properties().FirstOrDefault(x => x.Name is not ("phoneme" or "length" or "fixed")) is { } unknown)
                    throw new ArgumentException($"Phoneme [{i}] has an unknown key '{unknown.Name}'. A phoneme has only 'phoneme', 'length', and 'fixed'.");
                if (element["phoneme"] is not { Type: JTokenType.String } phoneme || (string?)phoneme != phonemes[i])
                    throw new ArgumentException($"Phoneme [{i}] must be \"{phonemes[i]}\", the same as now. The phonemes cannot be changed; send them in the order get_item returns.");
                if (element["fixed"] is not JValue { Type: JTokenType.Boolean } isFixed)
                    throw new ArgumentException($"'fixed' of phoneme [{i}] (\"{phonemes[i]}\") must be true or false.");

                var hasLength = element["length"] is { Type: not JTokenType.Null };
                var length = GetNumber(element["length"]);
                //固定しない音素は実際の長さを送り返せるように、範囲はエンジンに渡す固定の長さだけに当てる
                if ((bool)isFixed ? length is not (>= 0 and <= MaxLength) : hasLength && length is null)
                    throw new ArgumentException($"'length' of phoneme [{i}] (\"{phonemes[i]}\") must be a number of seconds from 0 to {MaxLength}.");
                if ((bool)isFixed)
                {
                    result[i] = length!.Value;
                }
                else
                {
                    //固定しない音素の長さはエンジンが決めるので、読んだ値（指定した長さか実際の長さ）のほかを送ってきたら、固定し忘れとして断る
                    if (hasLength && length != GetRequested(pronounce, i) && length != GetActual(pronounce, i))
                        throw new ArgumentException($"To pin phoneme [{i}] (\"{phonemes[i]}\") to {element["length"]!.ToString(Newtonsoft.Json.Formatting.None)} seconds, set 'fixed' to true. A phoneme that is not fixed takes the length the engine decides, so send its current 'length' or omit it.");
                    result[i] = -1;
                }
            }
            return result;
        }

        static double? GetNumber(JToken? token) => token switch
        {
            //long に収まらない整数は BigInteger で読まれる。範囲外として扱う
            JValue { Value: long value } => value,
            JValue { Value: BigInteger } => double.PositiveInfinity,
            JValue { Type: JTokenType.Float, Value: double value } => double.IsFinite(value) ? value : null,
            _ => null,
        };

        static double? GetRequested(VoiSonaTalkVoicePronounce pronounce, int index) =>
            pronounce.RequestedPhonemeDurations is { } requested && index < requested.Length && requested[index] >= 0 ? requested[index] : null;

        static double GetActual(VoiSonaTalkVoicePronounce pronounce, int index) =>
            pronounce.PhonemeDurations is { } durations && index < durations.Length ? durations[index] : 0;

        static double[] GetRequestedOrAuto(VoiSonaTalkVoicePronounce pronounce) =>
            [.. Enumerable.Range(0, pronounce.Phonemes?.Length ?? 0).Select(i => GetRequested(pronounce, i) ?? -1)];
    }
}
