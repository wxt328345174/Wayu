namespace Wayu;

// Only model instructions live here; no phrase table or automatic term injection.
internal static class Lexicon
{
    internal const int MaxEnglishPromptLength = 1200;
    internal const string DefaultEnglishPrompt = "将以下中文翻译成自然、简短的 VALORANT 游戏英语，保留原意和语气，只输出一行英文。";
    const string DefaultChinesePrompt = "将以下 VALORANT 游戏交流内容翻译成简体中文，保留原意和语气，只输出简短自然的译文。";

    internal static string Prompt(string text) => DefaultChinesePrompt + "\n" + text;
    internal static string EnglishPrompt(string text, string? custom) =>
        (custom ?? DefaultEnglishPrompt) + "\n" + text;
}
