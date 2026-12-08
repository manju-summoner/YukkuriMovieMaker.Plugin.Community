using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Plugin.Voice;
using YukkuriMovieMaker.Settings;

namespace YukkuriMovieMaker.Plugin.Community.Voice.IrodoriTTS;

internal class IrodoriTTSVoiceParameter : VoiceParameterBase
{
    [Display(Name = nameof(Texts.NumStepsName), Description = nameof(Texts.NumStepsDesc), ResourceType = typeof(Texts))]
    [TextBoxSlider("F0", "", 0, 120)]
    [Range(0, 120)]
    [DefaultValue(IrodoriTTSAPI.AutoNumSteps)]
    public int NumSteps { get; set => Set(ref field, value); } = IrodoriTTSAPI.AutoNumSteps;

    [Display(Name = nameof(Texts.CfgScaleTextName), Description = nameof(Texts.CfgScaleTextDesc), ResourceType = typeof(Texts))]
    [TextBoxSlider("F1", "", 0, 10)]
    [Range(0d, 10d)]
    [DefaultValue(3d)]
    public double CfgScaleText { get; set => Set(ref field, value); } = 3d;

    [Display(Name = nameof(Texts.CfgScaleSpeakerName), Description = nameof(Texts.CfgScaleSpeakerDesc), ResourceType = typeof(Texts))]
    [TextBoxSlider("F1", "", 0, 10)]
    [Range(0d, 10d)]
    [DefaultValue(5d)]
    public double CfgScaleSpeaker { get; set => Set(ref field, value); } = 5d;

    [Display(Name = nameof(Texts.StyleCaptionName), Description = nameof(Texts.StyleCaptionDesc), ResourceType = typeof(Texts))]
    [TextEditor(AcceptsReturn = true)]
    [DefaultValue("")]
    public string StyleCaption { get; set => Set(ref field, value); } = string.Empty;

    [Display(Name = nameof(Texts.CfgScaleStyleName), Description = nameof(Texts.CfgScaleStyleDesc), ResourceType = typeof(Texts))]
    [TextBoxSlider("F1", "", 0, 10)]
    [Range(0d, 10d)]
    [DefaultValue(IrodoriTTSStyleControls.DefaultCfgScaleStyle)]
    public double CfgScaleStyle { get; set => Set(ref field, value); } = IrodoriTTSStyleControls.DefaultCfgScaleStyle;

    [Display(Name = nameof(Texts.CfgScaleTagName), Description = nameof(Texts.CfgScaleTagDesc), ResourceType = typeof(Texts))]
    [TextBoxSlider("F1", "", 0, 10)]
    [Range(0d, 10d)]
    [DefaultValue(IrodoriTTSStyleControls.DefaultCfgScaleTag)]
    public double CfgScaleTag { get; set => Set(ref field, value); } = IrodoriTTSStyleControls.DefaultCfgScaleTag;

    internal IrodoriTTSStyleControls ToStyleControls() => new(StyleCaption, CfgScaleTag, CfgScaleStyle);

    [Display(Name = nameof(Texts.Checkpoint), Description = nameof(Texts.CheckpointDesc), ResourceType = typeof(Texts))]
    [FileSelector(FileGroupType.None)]
    [DefaultValue("")]
    public string Checkpoint { get; set => Set(ref field, value); } = string.Empty;
}
