using MeetingRecorder.Services;
using Xunit;

public class WerScorerTests
{
    [Fact]
    public void DifferenceAddsUpFiveMinuteStretches()
    {
        var final = new[] { (10.0, "one two three four"), (400.0, "five six") };
        Assert.Equal(0, WerScorer.Difference(final, final));
        // One word changed, and two the live pass never had.
        Assert.Equal(0.5, WerScorer.Difference(final, new[] { (12.0, "one two tree four") }));
        Assert.Equal(0, WerScorer.Difference(Array.Empty<(double, string)>(), final));
    }

    [Fact]
    public void CountsSubstitutionDeletionInsertion()
    {
        // ref: the cat sat on the mat  /  hyp: the bat sat the mat today
        var s = WerScorer.Wer("The cat sat on the mat.", "the bat sat the mat today");
        Assert.Equal(6, s.Reference);
        Assert.Equal(1, s.Substitutions);
        Assert.Equal(1, s.Deletions);
        Assert.Equal(1, s.Insertions);
        Assert.Equal(0.5, s.Rate, 6);
    }

    [Fact]
    public void IdenticalAfterNormalisationIsZero() =>
        Assert.Equal(0, WerScorer.Wer("Hello, World!", "hello world").Rate);

    [Fact]
    public void EmptyHypothesisIsAllDeletions()
    {
        var s = WerScorer.Wer("one two three", "");
        Assert.Equal((0, 3, 0), (s.Substitutions, s.Deletions, s.Insertions));
    }

    [Fact]
    public void CerIgnoresSpacing()
    {
        var s = WerScorer.Cer("회의를 시작합니다", "회의를시작 합니다");
        Assert.Equal(0, s.Rate);
        Assert.Equal(1, WerScorer.Cer("가나다", "가다").Deletions);
    }

    [Fact]
    public void TermAccuracyCountsOccurrences()
    {
        Assert.Equal(0.5, WerScorer.TermAccuracy("VoxMark and VoxMark", "voxmark and fox mark", new[] { "VoxMark" }));
        Assert.Null(WerScorer.TermAccuracy("nothing here", "x", new[] { "VoxMark" }));
    }
}
