using System.Runtime.InteropServices;

namespace Worklapse.Core.Suggestions;

/// <summary>
/// The words of one capture (or, for a starter, of several texts) and what it was: a project, or no project (null), for as
/// long as it lasted.
/// </summary>
public sealed record TrainingExample(IReadOnlyList<CaptureText> Texts, long? ProjectId, double Seconds)
{
    public TrainingExample(CaptureText text, long? projectId, double seconds) : this([text], projectId, seconds)
    {
    }
}

/// <summary>
/// Guesses which project a capture's words (<see cref="CaptureWords"/>) belong to, or none: multinomial naive Bayes,
/// each example counted by how long its capture lasted. Retrained from scratch whenever the labels change.
/// </summary>
public sealed class ProjectClassifier
{
    /// <summary>
    /// How much a word read off the screen counts against a title word. Screens hold hundreds of words, titles a few;
    /// tuned on a frame-labelled day (2026-06-17: 0.1, 0.3 and 1.0 gave 89%, 94% and 92%).
    /// </summary>
    public const double ScreenWordWeight = 0.3;

    /// <summary>
    /// Changes whenever what training gives or how it's written changes (the constants here, in <see cref="TrainingSet"/>
    /// and in <see cref="CaptureWords"/>, the examples <see cref="SuggestionEngine"/> reads, the format of
    /// <see cref="Write"/>, the key it's saved under), so that a classifier saved by another version is trained again.
    /// 2: the key counts the labelled days' screen words exactly (was all of them, in steps of 1000).
    /// </summary>
    public const int Version = 2;

    /// <summary>Added to every word's count, so a word never seen with a project doesn't rule it out.</summary>
    private const double Smoothing = 0.1;

    /// <summary>Evidence words shorter than this aren't shown.</summary>
    private const int MinEvidenceLength = 4;

    /// <summary>Examples are counted in units of this many seconds, so smoothing means the same at any capture interval.</summary>
    private const double SecondsPerCount = 10;

    private readonly long?[] _labels;
    private readonly double[] _logPriors;
    private readonly double[] _logTotals;

    /// <summary>Every word seen in training (prefixed, <see cref="CaptureWords"/>), by its id: the order it was first seen.</summary>
    private readonly Dictionary<string, int> _ids;

    /// <summary>
    /// A word's counts are entries <c>_first[id]</c> up to <c>_first[id + 1]</c>, one for each label it was seen with, in
    /// label order: most words are seen with one label, so this is far smaller than a count per word and label.
    /// </summary>
    private readonly int[] _first;

    private readonly int[] _entryLabels;
    private readonly double[] _entryCounts;

    private ProjectClassifier(long?[] labels, double[] logPriors, double[] logTotals, Dictionary<string, int> ids, int[] first,
        int[] entryLabels, double[] entryCounts)
    {
        _labels = labels;
        _logPriors = logPriors;
        _logTotals = logTotals;
        _ids = ids;
        _first = first;
        _entryLabels = entryLabels;
        _entryCounts = entryCounts;
    }

    /// <summary>What it can answer, in the order <see cref="Probabilities"/> gives them: projects, and null for none.</summary>
    public IReadOnlyList<long?> Labels => _labels;

    public bool IsEmpty => _labels.Length == 0;

    public static ProjectClassifier Train(IEnumerable<TrainingExample> examples)
    {
        var index = new Dictionary<long, int>();
        var noneIndex = -1;
        var labels = new List<long?>();
        var seconds = new List<double>();
        // Each label's count of each word, by the word's id, in the order the label first saw them.
        var counts = new List<Dictionary<int, double>>();
        var ids = new Dictionary<string, int>();
        var lookup = ids.GetAlternateLookup<ReadOnlySpan<char>>();
        var buffer = new char[64];

        foreach (var example in examples)
        {
            if (example.Seconds <= 0)
                continue;
            int i;
            if (example.ProjectId is { } project)
            {
                if (!index.TryGetValue(project, out i))
                    index[project] = i = Add(project);
            }
            else
            {
                if (noneIndex < 0)
                    noneIndex = Add(null);
                i = noneIndex;
            }
            seconds[i] += example.Seconds;
            var counted = (Counts: counts[i], Lookup: lookup, Weight: example.Seconds / SecondsPerCount);
            foreach (var text in example.Texts)
                CaptureWords.ForEach(text, ref buffer, counted, static (counted, word) =>
                {
                    // A new word becomes a string once, here; every other time it's only looked up.
                    if (!counted.Lookup.TryGetValue(word, out var id))
                        counted.Lookup[word] = id = counted.Lookup.Dictionary.Count;
                    CollectionsMarshal.GetValueRefOrAddDefault(counted.Counts, id, out _) += counted.Weight;
                });
        }

        var total = seconds.Sum();
        var logPriors = seconds.Select(s => Math.Log(s / total)).ToArray();
        // One more than the vocabulary: room for words never seen in training, which every label smooths alike.
        var vocabularySize = ids.Count + 1;
        var logTotals = counts.Select(c => Math.Log(c.Values.Sum() + Smoothing * vocabularySize)).ToArray();

        var first = new int[ids.Count + 1];
        foreach (var labelCounts in counts)
            foreach (var id in labelCounts.Keys)
                first[id + 1]++;
        for (var id = 0; id < ids.Count; id++)
            first[id + 1] += first[id];
        var next = first[..^1];
        var entryLabels = new int[first[^1]];
        var entryCounts = new double[first[^1]];
        for (var label = 0; label < counts.Count; label++)
            foreach (var (id, count) in counts[label])
            {
                var entry = next[id]++;
                (entryLabels[entry], entryCounts[entry]) = (label, count);
            }
        return new ProjectClassifier(labels.ToArray(), logPriors, logTotals, ids, first, entryLabels, entryCounts);

        int Add(long? label)
        {
            labels.Add(label);
            seconds.Add(0);
            counts.Add([]);
            return labels.Count - 1;
        }
    }

    /// <summary>How likely each of <see cref="Labels"/> is for these words; they add up to 1.</summary>
    public double[] Probabilities(IReadOnlyList<string> words) => Probabilities(words, out _);

    /// <summary>
    /// As <see cref="Probabilities(IReadOnlyList{string})"/>; and <paramref name="evidence"/>, how many words they rest on:
    /// those seen in training, each counted by its weight (<see cref="ScreenWordWeight"/>), for how sure a guess is
    /// (<see cref="Calibration"/>).
    /// </summary>
    internal double[] Probabilities(IReadOnlyList<string> words, out double evidence)
    {
        var scores = LogScores(words, out evidence);
        if (scores.Length == 0)
            return scores;
        var max = scores.Max();
        var sum = 0.0;
        for (var i = 0; i < scores.Length; i++)
            sum += scores[i] = Math.Exp(scores[i] - max);
        for (var i = 0; i < scores.Length; i++)
            scores[i] /= sum;
        return scores;
    }

    /// <summary>
    /// The words that pull most toward <paramref name="label"/> over the next best label, most first, each counted once
    /// per occurrence in <paramref name="words"/>: what a suggestion shows as its evidence.
    /// </summary>
    public List<string> Evidence(IEnumerable<IReadOnlyList<string>> words, long? label, int count)
    {
        var target = Array.IndexOf(_labels, label);
        if (target < 0)
            return [];
        var pull = new Dictionary<string, double>();
        foreach (var list in words)
            foreach (var word in list)
            {
                // Short words ("of", "to") pull, but say nothing to the developer.
                if (!_ids.TryGetValue(word, out var id) || word.Length - word.IndexOf(':') - 1 < MinEvidenceLength)
                    continue;
                var own = LogLikelihood(target, id);
                var best = double.NegativeInfinity;
                for (var i = 0; i < _labels.Length; i++)
                    if (i != target)
                        best = Math.Max(best, LogLikelihood(i, id));
                // With no other label to beat, the words most likely for this one.
                var gain = double.IsNegativeInfinity(best) ? own - Math.Log(Smoothing) + _logTotals[target] : own - best;
                pull[word] = pull.GetValueOrDefault(word) + Weight(word) * gain;
            }
        return pull.Where(p => p.Value > 0).OrderByDescending(p => p.Value).Take(count).Select(p => p.Key).ToList();
    }

    private double[] LogScores(IReadOnlyList<string> words, out double evidence)
    {
        evidence = 0;
        var scores = (double[])_logPriors.Clone();
        foreach (var word in words)
        {
            // A word no label has seen says nothing about which it belongs to, so it's left out. Counted, it wouldn't
            // count the same for all of them: smoothed, it scores log(Smoothing) less each label's total, so it would
            // pull toward the labels with the least history (4 nats a word between ten hours and ten minutes).
            if (!_ids.TryGetValue(word, out var id))
                continue;
            var weight = Weight(word);
            evidence += weight;
            for (var i = 0; i < scores.Length; i++)
                scores[i] += weight * LogLikelihood(i, id);
        }
        return scores;
    }

    private double LogLikelihood(int label, int id) => Math.Log(Count(label, id) + Smoothing) - _logTotals[label];

    private double Count(int label, int id)
    {
        for (var entry = _first[id]; entry < _first[id + 1]; entry++)
            if (_entryLabels[entry] == label)
                return _entryCounts[entry];
        return 0;
    }

    private static double Weight(string word) => word.StartsWith(CaptureWords.ScreenPrefix, StringComparison.Ordinal) ? ScreenWordWeight : 1;

    /// <summary>
    /// Writes the classifier as it is, to be read back exactly (<see cref="Read"/>). BinaryWriter writes little-endian on
    /// every OS, so the Windows and Linux builds read each other's.
    /// </summary>
    internal void Write(BinaryWriter writer)
    {
        writer.Write(_labels.Length);
        foreach (var label in _labels)
        {
            writer.Write(label.HasValue);
            writer.Write(label.GetValueOrDefault());
        }
        foreach (var logPrior in _logPriors)
            writer.Write(logPrior);
        foreach (var logTotal in _logTotals)
            writer.Write(logTotal);

        var words = new string[_ids.Count];
        foreach (var (word, id) in _ids)
            words[id] = word;
        writer.Write(words.Length);
        for (var id = 0; id < words.Length; id++)
        {
            writer.Write(words[id]);
            writer.Write(_first[id + 1] - _first[id]);
        }
        for (var entry = 0; entry < _entryLabels.Length; entry++)
        {
            writer.Write(_entryLabels[entry]);
            writer.Write(_entryCounts[entry]);
        }
    }

    /// <summary>A classifier as <see cref="Write"/> wrote it.</summary>
    /// <exception cref="InvalidDataException">What was read can't be one.</exception>
    internal static ProjectClassifier Read(BinaryReader reader)
    {
        var length = reader.BaseStream.Length;
        var labelCount = reader.ReadInt32();
        Check(labelCount >= 0 && labelCount <= length);
        var labels = new long?[labelCount];
        for (var i = 0; i < labelCount; i++)
        {
            var hasValue = reader.ReadBoolean();
            var value = reader.ReadInt64();
            labels[i] = hasValue ? value : null;
        }
        Check(labels.Distinct().Count() == labelCount);
        var logPriors = new double[labelCount];
        for (var i = 0; i < labelCount; i++)
            logPriors[i] = reader.ReadDouble();
        var logTotals = new double[labelCount];
        for (var i = 0; i < labelCount; i++)
            logTotals[i] = reader.ReadDouble();

        var wordCount = reader.ReadInt32();
        Check(wordCount >= 0 && wordCount <= length);
        var ids = new Dictionary<string, int>(wordCount);
        var first = new int[wordCount + 1];
        for (var id = 0; id < wordCount; id++)
        {
            Check(ids.TryAdd(reader.ReadString(), id));
            var entries = reader.ReadInt32();
            Check(entries > 0 && entries <= labelCount);
            first[id + 1] = first[id] + entries;
        }
        var entryLabels = new int[first[^1]];
        var entryCounts = new double[first[^1]];
        for (var id = 0; id < wordCount; id++)
            for (var entry = first[id]; entry < first[id + 1]; entry++)
            {
                entryLabels[entry] = reader.ReadInt32();
                entryCounts[entry] = reader.ReadDouble();
                Check(entryLabels[entry] >= 0 && entryLabels[entry] < labelCount && entryCounts[entry] > 0
                      && (entry == first[id] || entryLabels[entry] > entryLabels[entry - 1]));
            }
        return new ProjectClassifier(labels, logPriors, logTotals, ids, first, entryLabels, entryCounts);

        static void Check(bool valid)
        {
            if (!valid)
                throw new InvalidDataException("Not a saved classifier.");
        }
    }
}
