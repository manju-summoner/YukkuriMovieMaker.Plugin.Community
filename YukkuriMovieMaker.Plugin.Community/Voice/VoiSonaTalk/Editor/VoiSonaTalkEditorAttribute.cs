using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Windows;
using YukkuriMovieMaker.Commons;

namespace YukkuriMovieMaker.Plugin.Community.Voice.VoiSonaTalk.Editor
{
    internal class VoiSonaTalkEditorAttribute : PropertyEditorAttribute, IMcpPropertyValueHandler
    {
        public string Kind => VoiSonaTalkMcpPronounce.Kind;
        public string Format => VoiSonaTalkMcpPronounce.Format;

        public ValueTask<JToken?> GetValueAsync(McpPropertyContext context, CancellationToken token) =>
            new(VoiSonaTalkMcpPronounce.Get(GetPronounce(context)));

        public ValueTask<IReadOnlyList<McpValueOption>?> GetOptionsAsync(McpPropertyContext context, CancellationToken token) =>
            new((IReadOnlyList<McpValueOption>?)null);

        public ValueTask<Action> ParseAsync(McpPropertyContext context, JToken value, CancellationToken token) =>
            new(VoiSonaTalkMcpPronounce.Parse(GetPronounce(context), value));

        static VoiSonaTalkVoicePronounce GetPronounce(McpPropertyContext context) =>
            (VoiSonaTalkVoicePronounce)context.PropertyOwner;

        public override FrameworkElement Create()
        {
            return new VoiSonaTalkEditor();
        }

        public override void SetBindings(FrameworkElement control, object item, object propertyOwner, PropertyInfo propertyInfo)
        {
            if(control is not VoiSonaTalkEditor editor)
                return;
            if(propertyOwner is not VoiSonaTalkVoicePronounce pronounce)
                return;
            editor.Pronounce = pronounce;
        }
        public override void ClearBindings(FrameworkElement control)
        {
            if(control is not VoiSonaTalkEditor editor)
                return;
            editor.Pronounce = null;
        }
    }
}
