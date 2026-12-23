using System.Runtime.Versioning;
using CAMIPC.FeatureFinder;
using CAMIPC.ModelFormerTypes;

/**
 * A hole or a pocket of the part, by its sizes in millimetres. ENCY gives it twice and in the units of the project: as an item of the
 * operation that works on it, and as a feature it has recognised in the model.
 */
[SupportedOSPlatform("windows")]
public abstract class FakeShape(FakeEncy ency, string name, double top, double bottom) : ICamIpcModelItem, ICamIpcFeature
{
    protected double In(double mm) => FakeEncy.Carried(ency.Units == "imperial" ? mm / 25.4 : mm);
#pragma warning disable IDE1006
    /** A node of the model is named with the ones above it. */
    public string get_Caption() => "Part\\" + name;
    public string get_Id() => name;
    public abstract TCamApiFeatureType get_FeatureType();
    public bool get_IsValid() => true;
    public double get_ZMin() => In(bottom);
    public double get_ZMax() => In(top);
    public double get_Height() => In(top - bottom);
    public virtual int get_SubFeatureCount() => 0;
    public virtual ICamIpcFeature get_SubFeature(int index) => throw new ArgumentOutOfRangeException(nameof(index));
#pragma warning restore IDE1006
}

/** A blind hole. The operation drills it from its top to its bottom, measured to the end of its cylinder unless a test says otherwise. */
[SupportedOSPlatform("windows")]
public sealed class FakeHole(FakeEncy ency, string name, double diameter, double top, double bottom)
    : FakeShape(ency, name, top, bottom), ICamIpcHoleModelItem, ICamIpcHoleFeature
{
    private readonly double _top = top, _bottom = bottom;
    private readonly FakeEncy _project = ency;
    private readonly string _node = name;

    public THoleDrillTipCompensation Tip { get; init; } = THoleDrillTipCompensation.hdtToolTip;
    public double Chamfer { get; init; }
    public double Thread { get; init; }
    public double ThreadDepth { get; init; }
    /** False where ENCY recognises no hole in the model at this item: it was taken from a point, or from a face it knows no hole by. */
    public bool Shown { get; init; } = true;
    /** The diameters of the steps of the compound hole the model has here; none for a plain hole. NaN is a step ENCY cannot read. */
    public double[] Steps { get; init; } = [];
    /** The diameter in mm of the hole the model shows here, where ENCY's rounding makes it another than the operation's. */
    public double? InModel { get; init; }
    /** What ENCY recognises in the model at this item. */
    public FakeShape Recognized => Steps.Length > 0 ? new FakeCompoundHole(_project, _node, _top, _bottom,
        Steps.Select(step => new FakeHole(_project, _node, step, _top, _bottom)).ToArray())
        : InModel is { } rounded ? new FakeHole(_project, _node, rounded, _top, _bottom) : this;
#pragma warning disable IDE1006
    public override TCamApiFeatureType get_FeatureType() => TCamApiFeatureType.caftHole;
    public double get_Diameter() => double.IsNaN(diameter) ? throw new InvalidOperationException("No answer.") : In(diameter);
    public double get_TopLevel() => In(_top);
    public THoleTopLevelMode get_TopLevelMode() => THoleTopLevelMode.htlmManual;
    public double get_BottomLevel() => In(_bottom);
    public THoleBottomLevelMode get_BottomLevelMode() => THoleBottomLevelMode.hblmManual;
    public THoleDrillTipCompensation get_DrillTipCompensation() => Tip;
    public double get_TipAngle() => 118;
    public bool get_IsBlind() => true;
    public bool get_IsCrossHole() => false;
    public double get_ThreadOD() => In(Thread);
    public double get_ThreadHeight() => In(ThreadDepth);
    public double get_ThreadZMin() => In(_top - ThreadDepth);
    public double get_ThreadZMax() => In(_top);
    public double get_ChamferSize() => In(Chamfer);
    public double get_ChamferAngle() => 90;
#pragma warning restore IDE1006
}

/** A hole of several diameters, which ENCY gives as one feature with a feature for each step. */
[SupportedOSPlatform("windows")]
public sealed class FakeCompoundHole(FakeEncy ency, string name, double top, double bottom, FakeHole[] steps) : FakeShape(ency, name, top, bottom)
{
#pragma warning disable IDE1006
    public override TCamApiFeatureType get_FeatureType() => TCamApiFeatureType.caftComplexHole;
    public override int get_SubFeatureCount() => steps.Length;
    public override ICamIpcFeature get_SubFeature(int index) => steps[index];
#pragma warning restore IDE1006
}

[SupportedOSPlatform("windows")]
public sealed class FakePocket(FakeEncy ency, string name, double depth, double cornerRadius, double floorRadius)
    : FakeShape(ency, name, 0, -depth), ICamIpcPocketFeature
{
#pragma warning disable IDE1006
    public override TCamApiFeatureType get_FeatureType() => TCamApiFeatureType.caftPocket;
    public double get_BottomRadius() => In(floorRadius);
    public double get_MinCornerRadius() => In(cornerRadius);
    public TCamApiPocketType get_PocketType() => TCamApiPocketType.captPocket;
    public bool get_IsThroughFeature() => false;
#pragma warning restore IDE1006
}
