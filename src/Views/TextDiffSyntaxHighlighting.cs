using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Media;
using Avalonia.Media.Immutable;

using TextMateSharp.Grammars;
using TextMateSharp.Registry;
using TextMateSharp.Themes;
using TextMateFontStyle = TextMateSharp.Themes.FontStyle;

namespace SourceGit.Views
{
    internal sealed class TextDiffSyntaxHighlighting
    {
        public readonly record struct Span(int Start, int End, IBrush Foreground, TextMateFontStyle FontStyle);

        private TextDiffSyntaxHighlighting(
            Dictionary<Models.TextDiffLine, Span[]> oldTokens,
            Dictionary<Models.TextDiffLine, Span[]> newTokens)
        {
            _oldTokens = oldTokens;
            _newTokens = newTokens;
        }

        public Span[] GetTokens(Models.TextDiffLine line, bool isOld)
        {
            var tokens = isOld ? _oldTokens : _newTokens;
            return tokens.GetValueOrDefault(line);
        }

        public static async Task<TextDiffSyntaxHighlighting> LoadAsync(
            Models.DiffOption option, Models.TextDiff diff, bool isDark, CancellationToken cancellationToken)
        {
            var themeName = isDark ? ThemeName.DarkPlus : ThemeName.LightPlus;
            var options = new Models.RegistryOptionsWrapper(themeName, cacheGrammars: false);
            var scope = options.GetScope(option.Path);
            if (string.IsNullOrEmpty(scope))
                return null;

            // A clipped patch can start or resume inside a multiline token.
            var source = diff;
            if (diff.IgnoresWhitespace || HasGaps(diff.Lines))
            {
                source = await Commands.Diff.ReadSyntaxSourceAsync(diff.Repository, option, cancellationToken).ConfigureAwait(false);
                // The worktree or index may have changed since the displayed patch was read.
                if (source == null ||
                    !source.OldHash.Equals(diff.OldHash, StringComparison.Ordinal) ||
                    !source.NewHash.Equals(diff.NewHash, StringComparison.Ordinal))
                    return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var registry = new Registry(options);
            var grammar = registry.LoadGrammar(scope);
            if (grammar == null)
                return null;

            var theme = registry.GetTheme();
            var foregrounds = new Dictionary<int, IBrush>();
            foreach (var color in theme.GetColorMap())
            {
                var value = color.Length == 9 ? $"#{color[7..]}{color[1..7]}" : color;
                foregrounds[theme.GetColorId(color)] = new ImmutableSolidColorBrush(Color.Parse(value));
            }

            var oldTokens = TokenizeSide(grammar, theme, foregrounds, source.Lines, diff.Lines, true, cancellationToken);
            var newTokens = TokenizeSide(grammar, theme, foregrounds, source.Lines, diff.Lines, false, cancellationToken);
            return new TextDiffSyntaxHighlighting(oldTokens, newTokens);
        }

        private static bool HasGaps(List<Models.TextDiffLine> lines)
        {
            var oldLine = 0;
            var newLine = 0;
            foreach (var line in lines)
            {
                if ((line.OldLineNumber > 0 && line.OldLineNumber != ++oldLine) ||
                    (line.NewLineNumber > 0 && line.NewLineNumber != ++newLine))
                    return true;
            }

            return false;
        }

        private static Dictionary<Models.TextDiffLine, Span[]> TokenizeSide(
            IGrammar grammar, Theme theme, Dictionary<int, IBrush> foregrounds, List<Models.TextDiffLine> source, List<Models.TextDiffLine> diff,
            bool isOld, CancellationToken cancellationToken)
        {
            var requested = new Dictionary<int, Models.TextDiffLine>();
            var lastLine = 0;
            foreach (var line in diff)
            {
                var number = isOld ? line.OldLineNumber : line.NewLineNumber;
                if (number > 0)
                {
                    requested[number] = line;
                    lastLine = number;
                }
            }

            var tokens = new Dictionary<Models.TextDiffLine, Span[]>();
            if (requested.Count == 0)
                return tokens;

            IStateStack state = null;
            var nextLine = 1;
            foreach (var line in source)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var number = isOld ? line.OldLineNumber : line.NewLineNumber;
                if (number == 0)
                    continue;

                if (number != nextLine++)
                    break;

                var content = line.Content.TrimEnd('\r');
                var start = Stopwatch.GetTimestamp();
                var result = grammar.TokenizeLine(content, state, s_lineTimeout);
                // A timed-out line may leave an incomplete state for all following lines.
                if (Stopwatch.GetElapsedTime(start) >= s_lineTimeout)
                    break;

                state = result.RuleStack;

                // With whitespace ignored, a shared context row may differ from one version.
                if (requested.TryGetValue(number, out var displayed) &&
                    (ReferenceEquals(line, displayed) || content.Equals(displayed.Content.TrimEnd('\r'), StringComparison.Ordinal)))
                    tokens[displayed] = StyleTokens(result.Tokens, theme, foregrounds);

                if (number == lastLine)
                    break;
            }

            return tokens;
        }

        private static Span[] StyleTokens(IToken[] tokens, Theme theme, Dictionary<int, IBrush> foregrounds)
        {
            var spans = new List<Span>();
            foreach (var token in tokens)
            {
                if (token.Scopes is not { Count: > 0 } scopes)
                    continue;

                var foreground = 0;
                var fontStyle = TextMateFontStyle.None;
                foreach (var rule in theme.Match(scopes))
                {
                    if (foreground == 0 && rule.foreground > 0)
                        foreground = rule.foreground;

                    if (fontStyle == TextMateFontStyle.None && rule.fontStyle > TextMateFontStyle.None)
                        fontStyle = rule.fontStyle;
                }

                if (foreground != 0 || fontStyle != TextMateFontStyle.None)
                    spans.Add(new Span(token.StartIndex, token.EndIndex, foregrounds.GetValueOrDefault(foreground), fontStyle));
            }

            return spans.ToArray();
        }

        private static readonly TimeSpan s_lineTimeout = TimeSpan.FromSeconds(2);
        private readonly Dictionary<Models.TextDiffLine, Span[]> _oldTokens;
        private readonly Dictionary<Models.TextDiffLine, Span[]> _newTokens;
    }
}
