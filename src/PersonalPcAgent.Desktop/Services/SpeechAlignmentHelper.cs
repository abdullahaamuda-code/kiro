using System.Text.RegularExpressions;

namespace PersonalPcAgent.Desktop.Services;

public sealed record TeleprompterSlice(
    string SpokenPart,
    string RemainingPart,
    bool HasMoreContent);

/// <summary>
/// Builds weighted word-level timing maps for spoken audio so floating teleprompter
/// highlighting stays synchronized with speech cadence across both short and long replies.
/// </summary>
public sealed class SpeechAlignmentHelper
{
    private sealed record WordTiming(string Word, double StartWeight, double EndWeight, int SentenceIndex);

    private readonly List<WordTiming> _words = [];
    private readonly List<string> _sentences = [];
    private readonly double _totalWeight;

    public string FullNormalizedText { get; }

    public SpeechAlignmentHelper(string? spokenText)
    {
        FullNormalizedText = NormalizeForCaption(spokenText);
        if (string.IsNullOrWhiteSpace(FullNormalizedText))
        {
            _totalWeight = 1.0;
            return;
        }

        var rawSentences = Regex.Split(FullNormalizedText, @"(?<=[.!?])\s+|\n+")
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();

        if (rawSentences.Count == 0)
        {
            rawSentences.Add(FullNormalizedText);
        }

        var cursorWeight = 0.0;
        for (var sIdx = 0; sIdx < rawSentences.Count; sIdx++)
        {
            var sentence = rawSentences[sIdx];
            _sentences.Add(sentence);

            var tokens = sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (var word in tokens)
            {
                // Weight by approximate spoken duration (letters + pause punctuation)
                var cleanLen = word.Count(char.IsLetterOrDigit);
                var pauseWeight = word.EndsWith('.') || word.EndsWith('!') || word.EndsWith('?') ? 4.2
                    : (word.EndsWith(',') || word.EndsWith(';') || word.EndsWith(':') ? 2.0 : 0.0);
                var durationWeight = Math.Max(2.2, cleanLen) + 1.1 + pauseWeight;

                _words.Add(new WordTiming(word, cursorWeight, cursorWeight + durationWeight, sIdx));
                cursorWeight += durationWeight;
            }
        }

        _totalWeight = Math.Max(1.0, cursorWeight);
    }

    public TeleprompterSlice GetWindowSlice(float progress, int maxWindowChars = 155)
    {
        if (_words.Count == 0)
        {
            return new TeleprompterSlice(string.Empty, string.Empty, false);
        }

        // Slight lead compensates for WaveOut buffer latency & trailing silence so highlighted words stay locked to speech.
        var p = Math.Clamp(progress * 1.09f + 0.03f, 0f, 1f);
        var targetWeight = p * _totalWeight;

        var activeWordIdx = 0;
        for (var i = 0; i < _words.Count; i++)
        {
            if (targetWeight >= _words[i].StartWeight)
            {
                activeWordIdx = i;
            }
            else
            {
                break;
            }
        }

        var activeSentenceIdx = _words[activeWordIdx].SentenceIndex;

        // Build rolling 2-3 line slice anchored cleanly on the active sentence (or word window if single long sentence)
        var sentenceWords = _words.Where(w => w.SentenceIndex == activeSentenceIdx).ToList();
        var activePosInSentence = sentenceWords.FindIndex(w => w.StartWeight == _words[activeWordIdx].StartWeight);
        if (activePosInSentence < 0)
        {
            activePosInSentence = 0;
        }

        // If a sentence itself exceeds maxWindowChars, slide cleanly inside that sentence by chunk bounds
        var startIdx = 0;
        var runningChars = 0;
        for (var i = 0; i < sentenceWords.Count; i++)
        {
            var len = sentenceWords[i].Word.Length + 1;
            if (i <= activePosInSentence && runningChars + len > maxWindowChars && i > 0)
            {
                startIdx = Math.Max(0, i - 2);
                runningChars = sentenceWords.Skip(startIdx).Take(i - startIdx + 1).Sum(w => w.Word.Length + 1);
            }
            else if (i <= activePosInSentence)
            {
                runningChars += len;
            }
        }

        var visibleWords = new List<string>();
        var totalVisibleChars = 0;
        for (var i = startIdx; i < sentenceWords.Count; i++)
        {
            var w = sentenceWords[i].Word;
            if (visibleWords.Count > 0 && totalVisibleChars + w.Length + 1 > maxWindowChars)
            {
                break;
            }
            visibleWords.Add(w);
            totalVisibleChars += w.Length + 1;
        }

        var spokenCount = Math.Clamp((activePosInSentence - startIdx) + 1, 0, visibleWords.Count);
        var spoken = string.Join(" ", visibleWords.Take(spokenCount));
        var remaining = spokenCount < visibleWords.Count
            ? (spoken.Length > 0 ? " " : string.Empty) + string.Join(" ", visibleWords.Skip(spokenCount))
            : string.Empty;

        var hasMore = FullNormalizedText.Length > visibleWords.Sum(w => w.Length + 1) + 12;
        return new TeleprompterSlice(spoken, remaining, hasMore);
    }

    public static string NormalizeForCaption(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var clean = Regex.Replace(text, @"<spoken_summary>|</spoken_summary>", "", RegexOptions.IgnoreCase);
        clean = Regex.Replace(clean, @"\[([^\]]+)\]\((https?://[^\)]+)\)", "$1");
        clean = Regex.Replace(clean, @"https?://\S+", "link");
        clean = clean.Replace("**", "").Replace("`", "").Replace("##", "").Replace("#", "");
        clean = Regex.Replace(clean, @"\s+", " ").Trim();
        return clean;
    }
}
