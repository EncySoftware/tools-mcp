using ToolsMcp;
using Xunit;

public class OperationAnswerMergeTests
{
    [Theory]
    [InlineData("slot")]
    [InlineData("shoulder")]
    public void SwitchingFromPocketOnlyClearsInheritedPocketDimensions(string mode)
    {
        var old = new ProjectPlanGeometry("op", "pocket", 10, 12, 4, BottomRadiusMm: 1, PassDepthMm: 3);
        var next = new ProjectPlanGeometry("op", mode);
        var merged = OperationAnswerStore.Merge(old, next);
        Assert.Equal(new ProjectPlanGeometry("op", mode, 10, 12, 4), merged);
        Assert.Equal(old, OperationAnswerStore.Merge(old, new("op")));
        var explicitFields = OperationAnswerStore.Merge(old, next with { BottomRadiusMm = 0, PassDepthMm = 2 });
        Assert.Equal(0, explicitFields.BottomRadiusMm);
        Assert.Equal(2, explicitFields.PassDepthMm);
    }

    [Fact]
    public void AnExplicitCornerChoiceReplacesOnlyTheInheritedAlternative()
    {
        var radius = new ProjectPlanGeometry("op", InnerRadiusMm: 2);
        var none = new ProjectPlanGeometry("op", NoInsideCorner: true);
        Assert.Equal(none, OperationAnswerStore.Merge(radius, none));
        Assert.Equal(radius with { NoInsideCorner = false }, OperationAnswerStore.Merge(none, radius));
        var conflict = radius with { NoInsideCorner = true };
        Assert.Equal(conflict, OperationAnswerStore.Merge(none, conflict));
    }

    [Fact]
    public void OpenProjectAllowsRememberingAndReadingButRejectsConflictingAnswers()
    {
        var dir = Directory.CreateTempSubdirectory("open-project-answers-");
        try
        {
            string path = Path.Combine(dir.FullName, "part.stcp");
            File.WriteAllText(path, "saved");
            using var open = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            var store = new OperationAnswerStore(Path.Combine(dir.FullName, "answers"));
            var op = new ProjectAuditRow("op", "Slot", "TST2DContouringOp", null, null, null,
                new("needsInput", ["width"], []), new(Operation: "slot", Depth: 12));
            var report = new AuditReport(1, path, "metric", 0, [op], [], [], ProjectModified: false);
            var original = new ProjectPlanGeometry("op", WidthMm: 10, NoInsideCorner: true);
            Assert.StartsWith("Remembered", store.Remember(report, original));
            Assert.Equal(original, store.Read(report)["op"]);
            Assert.StartsWith("ERROR: Invalid geometry override", store.Remember(report, original with { InnerRadiusMm = 2 }));
            Assert.Equal(original, store.Read(report)["op"]);
            open.WriteByte(0);
            open.Flush();
            Assert.Empty(store.Read(report));
        }
        finally { dir.Delete(true); }
    }
}
