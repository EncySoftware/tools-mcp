using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;

namespace ToolsMcp;

/// <summary>
/// Deterministic CNC engineering calculators (zero network calls): milling feeds/speeds &amp; Kienzle power,
/// assembly clearance &amp; rigidity diagnostics, and companion operation planning.
/// </summary>
[McpServerToolType]
public partial class EngineeringTools
{
    [GeneratedRegex(@"^[a-zA-Z0-9 -]{1,32}$")]
    private static partial Regex TolerancePattern();
    private readonly record struct KienzleMaterial(string Name, double Kc11, double Mc);

    private static readonly Dictionary<string, KienzleMaterial> IsoMaterials = new(StringComparer.OrdinalIgnoreCase)
    {
        ["P"] = new("Steel (ISO P)", 1800.0, 0.25),
        ["M"] = new("Stainless steel (ISO M)", 2100.0, 0.25),
        ["K"] = new("Cast iron (ISO K)", 1200.0, 0.26),
        ["N"] = new("Non-ferrous / Aluminum (ISO N)", 700.0, 0.23),
        ["S"] = new("Heat-resistant superalloys / Ti (ISO S)", 2600.0, 0.25),
        ["H"] = new("Hardened steel (ISO H)", 3200.0, 0.28),
    };

    private static readonly Dictionary<double, double> IsoCoarsePitches = new()
    {
        [3.0] = 0.5,
        [3.5] = 0.6,
        [4.0] = 0.7,
        [5.0] = 0.8,
        [6.0] = 1.0,
        [7.0] = 1.0,
        [8.0] = 1.25,
        [10.0] = 1.5,
        [12.0] = 1.75,
        [14.0] = 2.0,
        [16.0] = 2.0,
        [18.0] = 2.5,
        [20.0] = 2.5,
        [22.0] = 2.5,
        [24.0] = 3.0,
    };

    /**
     * Where a metric thread's tap drill (DIN 336) is not nominal minus pitch to 0.05 mm. Makers publish the standard
     * drill as a tap's pilot and the site compares it exactly: M8 planned from 6.75 mm met almost none of its taps.
     */
    private static readonly (double Nominal, double Pitch, double Drill)[] StandardTapDrills =
    [
        (4.5, 0.75, 3.7), (8, 1.25, 6.8), (9, 1.25, 7.8), (12, 1.75, 10.2),
        (6, 0.75, 5.2), (7, 0.75, 6.2), (8, 0.75, 7.2), (9, 0.75, 8.2), (10, 0.75, 9.2),
        (10, 1.25, 8.8), (12, 1.25, 10.8), (14, 1.25, 12.8),
    ];

    /**
     * The largest drill a plan asks find_tools_for_operation for. Drills come in every whole millimetre up to it and hardly
     * any are larger: a plan that asked for a Ø114 mm one found nothing.
     */
    private const double LargestDrillMm = 100.0;

    [McpServerTool(Name = "calculate_cutting", ReadOnly = true), Description(
        "Deterministic CNC milling calculator: computes spindle speed n (RPM, clamped to maxRpm with effective Vc warning), " +
        "radial chip thinning factor and fz_effective, table feed vf (mm/min), MRR (cm³/min), mean chip thickness hm (mm), " +
        "Kienzle cutting power Pc (kW), motor power and torque Mc (N·m) with maxPowerKw warning, and L/D rigidity rating.")]
    public string CalculateCutting(
        [Description("Tool cutting diameter, mm")] double diameterMm,
        [Description("Number of cutting flutes/teeth")] int flutes,
        [Description("Target cutting speed Vc, m/min")] double vcMMin,
        [Description("Target feed per tooth fz, mm/tooth")] double fzMm,
        [Description("Axial depth of cut ap, mm")] double apMm,
        [Description("Radial width of cut ae, mm")] double aeMm,
        [Description("ISO material group: P (steel, default), M (stainless), K (cast iron), N (aluminum), S (superalloy/Ti), H (hardened)")]
        string isoMaterial = "P",
        [Description("Tool overhang / stickout from holder, mm (defaults to 3 * diameterMm)")] double? overhangMm = null,
        [Description("Machine spindle maximum RPM (optional)")] double? maxRpm = null,
        [Description("Machine spindle maximum power, kW (optional)")] double? maxPowerKw = null,
        [Description("Spindle drive mechanical efficiency, 0 < efficiency <= 1 (default 0.85)")] double efficiency = 0.85,
        [Description("Compensate programmed fz for radial chip thinning when ae < D/2 (default false)")]
        bool compensateChipThinning = false)
    {
        if (!IsPositive(diameterMm)) return "ERROR: diameterMm must be positive";
        if (flutes < 1) return "ERROR: flutes must be at least 1";
        if (!IsPositive(vcMMin)) return "ERROR: vcMMin must be positive";
        if (!IsPositive(fzMm)) return "ERROR: fzMm must be positive";
        if (!IsPositive(apMm)) return "ERROR: apMm must be positive";
        if (!IsPositive(aeMm)) return "ERROR: aeMm must be positive";
        if (aeMm > diameterMm + 1e-9) return "ERROR: aeMm cannot exceed diameterMm";
        if (overhangMm is { } ov && !IsPositive(ov)) return "ERROR: overhangMm must be positive";
        if (maxRpm is { } mr && !IsPositive(mr)) return "ERROR: maxRpm must be positive";
        if (maxPowerKw is { } mp && !IsPositive(mp)) return "ERROR: maxPowerKw must be positive";
        if (!double.IsFinite(efficiency) || efficiency <= 0 || efficiency > 1.0)
            return "ERROR: efficiency must be in (0, 1]";

        string isoKey = string.IsNullOrWhiteSpace(isoMaterial) ? "P" : isoMaterial.Trim().ToUpperInvariant();
        if (!IsoMaterials.TryGetValue(isoKey, out var mat))
            return "ERROR: isoMaterial must be one of P, M, K, N, S, H";

        double ae = Math.Min(aeMm, diameterMm);
        double overhang = overhangMm ?? (3.0 * diameterMm);
        double u = ae / diameterMm; // radial engagement ratio in (0, 1]

        // Spindle speed (RPM) and clamping to maxRpm
        double idealRpm = 1000.0 * vcMMin / (Math.PI * diameterMm);
        bool rpmClamped = maxRpm is { } rpmCap && idealRpm > rpmCap;
        double n = rpmClamped ? maxRpm!.Value : idealRpm;
        double vcEffective = rpmClamped ? (Math.PI * diameterMm * n / 1000.0) : vcMMin;

        // Exact radial chip thinning factor when ae < D/2: rctf = 2 * sqrt(ae/D - (ae/D)^2)
        bool hasThinning = u < 0.5;
        double rctf = hasThinning ? 2.0 * Math.Sqrt(Math.Max(0.0, u - u * u)) : 1.0;
        double fzEffective = (compensateChipThinning && hasThinning && rctf > 0) ? (fzMm / rctf) : fzMm;
        double hex = fzEffective * rctf; // actual maximum chip thickness

        // Table feed and material removal rate
        double vf = n * flutes * fzEffective;
        double mrr = apMm * ae * vf / 1000.0; // cm³/min

        // Exact arc-averaged mean chip thickness hm
        double cosPhi = Math.Clamp(1.0 - 2.0 * u, -1.0, 1.0);
        double phi = Math.Acos(cosPhi);
        double hm = phi > 1e-12 ? fzEffective * (2.0 * u / phi) : fzEffective * Math.Sqrt(u);

        // Kienzle specific cutting force, power and torque
        double kc = mat.Kc11 * Math.Pow(Math.Max(hm, 1e-4), -mat.Mc);
        double pcKw = mrr * kc / 60_000.0; // net cutting power at spindle, kW
        double motorKw = pcKw / efficiency; // required spindle motor power, kW
        double mcNm = 30_000.0 * pcKw / (Math.PI * n); // torque at spindle, N·m

        if (!double.IsFinite(n) || n <= 0 || !double.IsFinite(vf) || !double.IsFinite(mrr)
            || !double.IsFinite(pcKw) || !double.IsFinite(motorKw) || !double.IsFinite(mcNm))
            return "ERROR: extreme input values caused numeric overflow; check diameterMm, vcMMin, fzMm, apMm, aeMm, and flutes";

        // Overhang rigidity
        double ld = overhang / diameterMm;
        string rigidity = ld <= 3.0 ? "rigid" : ld <= 5.0 ? "moderate" : "chatter risk";

        var warnings = new List<string>();
        if (rpmClamped)
            warnings.Add($"Spindle speed clamped to maxRpm ({Fmt(n, 0)} rpm vs ideal {Fmt(idealRpm, 0)} rpm) — effective Vc reduced to {Fmt(vcEffective, 1)} m/min.");
        if (compensateChipThinning && hasThinning && rctf < 0.35)
        {
            string boost = rctf > 0 ? $" boosts fz by {Fmt(1.0 / rctf, 2)}× to {Fmt(fzEffective, 4)} mm/tooth" : "";
            warnings.Add($"Extreme radial chip thinning compensation (factor {Fmt(rctf, 4)}, ae/D = {Fmt(u * 100, 2)}%){boost} — verify tool strength and machine feed/acceleration limits.");
        }
        if (maxPowerKw is { } pCap && motorKw > pCap)
            warnings.Add($"Power overload: required motor power {Fmt(motorKw, 2)} kW (net Pc {Fmt(pcKw, 2)} kW at {Fmt(efficiency * 100, 0)}% efficiency) exceeds maxPowerKw ({Fmt(pCap, 2)} kW).");
        if (ld > 5.0)
            warnings.Add($"High overhang L/D = {Fmt(ld, 2)} (>5) — chatter risk; reduce radial engagement or use a shorter/damped holder.");

        var sb = new StringBuilder();
        sb.AppendLine($"Cutting Calculation — Ø{Replies.Mm(diameterMm)} mm × {flutes}F, {mat.Name}");
        sb.AppendLine($"Engagement: ap = {Replies.Mm(apMm)} mm, ae = {Replies.Mm(ae)} mm ({Fmt(u * 100, 1)}% D)");
        sb.AppendLine($"Spindle speed n: {Fmt(n, 0)} rpm (Vc effective: {Fmt(vcEffective, 1)} m/min)");
        sb.AppendLine($"Chip thinning factor: {Fmt(rctf, 4)}" + (hasThinning
            ? (compensateChipThinning
                ? $" (compensated: fz_effective = {Fmt(fzEffective, 4)} mm/tooth, hex = {Fmt(hex, 4)} mm)"
                : $" (uncompensated: fz_effective = {Fmt(fzEffective, 4)} mm/tooth, actual hex = {Fmt(hex, 4)} mm)")
            : " (none, ae >= D/2)"));
        sb.AppendLine($"Table feed vf: {Fmt(vf, 1)} mm/min");
        sb.AppendLine($"MRR (Q): {Fmt(mrr, 2)} cm³/min");
        sb.AppendLine($"Mean chip thickness hm: {Fmt(hm, 4)} mm (kc = {Fmt(kc, 0)} N/mm²)");
        sb.AppendLine($"Cutting power Pc: {Fmt(pcKw, 2)} kW (motor input at {Fmt(efficiency * 100, 0)}% eff: {Fmt(motorKw, 2)} kW)");
        sb.AppendLine($"Spindle torque Mc: {Fmt(mcNm, 2)} N·m");
        sb.AppendLine($"Rigidity (L/D): {Fmt(ld, 2)} ({Replies.Mm(overhang)} / {Replies.Mm(diameterMm)} mm) — {rigidity}"
            + (overhangMm == null ? " if the overhang is 3 × D: overhangMm was not given" : ""));

        if (warnings.Count > 0)
        {
            sb.AppendLine("Warnings:");
            foreach (var w in warnings) sb.AppendLine("  - WARNING: " + w);
        }

        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "check_assembly_clearance", ReadOnly = true), Description(
        "Deterministic tool-assembly clearance and rigidity check: evaluates L/D deflection risk, clamping depth " +
        "(warns below max(15, 2 * shankD)), required reach sufficiency (fails if stickout < requiredReach), " +
        "and machine magazine length/diameter envelope limits.")]
    public string CheckAssemblyClearance(
        [Description("Cutting diameter, mm")] double cuttingDiameterMm,
        [Description("Tool stickout / projection beyond holder nose, mm")] double stickoutMm,
        [Description("Clamping depth inside collet or holder, mm")] double clampingDepthMm,
        [Description("Shank diameter, mm (defaults to cuttingDiameterMm)")] double? shankDiameterMm = null,
        [Description("Total assembly gauge length from spindle gauge line to tool tip, mm (optional)")] double? gaugeLengthMm = null,
        [Description("Required machining reach / depth, mm (optional)")] double? requiredReachMm = null,
        [Description("Maximum outer diameter of the holder body, mm (required to confirm magazine diameter clearance)")] double? maxHolderDiameterMm = null,
        [Description("Machine magazine maximum allowed tool length, mm (optional)")] double? machineMaxToolLengthMm = null,
        [Description("Machine magazine maximum allowed tool/holder diameter, mm (optional)")] double? machineMaxToolDiameterMm = null)
    {
        if (!IsPositive(cuttingDiameterMm)) return "ERROR: cuttingDiameterMm must be positive";
        if (!IsPositive(stickoutMm)) return "ERROR: stickoutMm must be positive";
        if (!double.IsFinite(clampingDepthMm) || clampingDepthMm < 0) return "ERROR: clampingDepthMm must be non-negative";
        if (shankDiameterMm is { } sd && !IsPositive(sd)) return "ERROR: shankDiameterMm must be positive";
        if (gaugeLengthMm is { } gl && !IsPositive(gl)) return "ERROR: gaugeLengthMm must be positive";
        if (requiredReachMm is { } rr && !IsPositive(rr)) return "ERROR: requiredReachMm must be positive";
        if (maxHolderDiameterMm is { } hd && !IsPositive(hd)) return "ERROR: maxHolderDiameterMm must be positive";
        if (machineMaxToolLengthMm is { } ml && !IsPositive(ml)) return "ERROR: machineMaxToolLengthMm must be positive";
        if (machineMaxToolDiameterMm is { } md && !IsPositive(md)) return "ERROR: machineMaxToolDiameterMm must be positive";

        double shankD = shankDiameterMm ?? cuttingDiameterMm;
        var checks = new List<(string Status, string Area, string Detail)>();

        // 1. L/D ratio & deflection risk (governed by the smaller of cutting diameter and shank diameter)
        double governingDia = Math.Min(cuttingDiameterMm, shankD);
        double ld = stickoutMm / governingDia;
        string govNote = governingDia < cuttingDiameterMm ? $" (governing shank Ø{Replies.Mm(governingDia)} mm)" : "";
        if (ld <= 3.0)
            checks.Add(("PASS", "Rigidity (L/D)", $"L/D = {Fmt(ld, 2)}{govNote} (<= 3) — rigid, low deflection risk."));
        else if (ld <= 5.0)
            checks.Add(("WARN", "Rigidity (L/D)", $"L/D = {Fmt(ld, 2)}{govNote} (3–5) — moderate deflection risk; monitor chatter and radial engagement."));
        else
            checks.Add(("WARN", "Rigidity (L/D)", $"L/D = {Fmt(ld, 2)}{govNote} (> 5) — high deflection & chatter risk (bending scales as (L/D)³)."));

        // 2. Clamping depth check: fail if <= 0, warn if < max(15, 2 * shankD)
        double minClamp = Math.Max(15.0, 2.0 * shankD);
        if (clampingDepthMm <= 0)
            checks.Add(("FAIL", "Clamping depth",
                $"{Replies.Mm(clampingDepthMm)} mm — tool is not clamped in the holder (minimum recommended {Replies.Mm(minClamp)} mm)."));
        else if (clampingDepthMm < minClamp)
            checks.Add(("WARN", "Clamping depth",
                $"{Replies.Mm(clampingDepthMm)} mm < minimum recommended {Replies.Mm(minClamp)} mm (max(15, 2×Ø{Replies.Mm(shankD)})) — risk of pull-out or excessive runout."));
        else
            checks.Add(("PASS", "Clamping depth",
                $"{Replies.Mm(clampingDepthMm)} mm >= {Replies.Mm(minClamp)} mm minimum recommended."));

        // 2b. Assembly geometry sanity: gauge length cannot be shorter than stickout
        if (gaugeLengthMm is { } gaugeCheck && gaugeCheck < stickoutMm)
            checks.Add(("FAIL", "Gauge length",
                $"Gauge length {Replies.Mm(gaugeCheck)} mm is shorter than stickout {Replies.Mm(stickoutMm)} mm — physically impossible assembly geometry."));

        // 3. Reach sufficiency
        if (requiredReachMm is { } reach)
        {
            double margin = stickoutMm - reach;
            if (margin < 0)
                checks.Add(("FAIL", "Reach",
                    $"Stickout {Replies.Mm(stickoutMm)} mm is shorter than required reach {Replies.Mm(reach)} mm by {Replies.Mm(-margin)} mm."));
            else if (margin < 2.0)
                checks.Add(("WARN", "Reach",
                    $"Stickout {Replies.Mm(stickoutMm)} mm clears required reach {Replies.Mm(reach)} mm by only {Replies.Mm(margin)} mm (tight axial clearance)."));
            else
                checks.Add(("PASS", "Reach",
                    $"Stickout {Replies.Mm(stickoutMm)} mm clears required reach {Replies.Mm(reach)} mm (+{Replies.Mm(margin)} mm margin)."));
        }

        // 4. Magazine length envelope
        if (machineMaxToolLengthMm is { } maxLen)
        {
            if (gaugeLengthMm is { } gauge && gauge >= stickoutMm)
            {
                if (gauge > maxLen)
                    checks.Add(("FAIL", "Magazine length",
                        $"Gauge length {Replies.Mm(gauge)} mm exceeds machine max tool length {Replies.Mm(maxLen)} mm by {Replies.Mm(gauge - maxLen)} mm."));
                else
                    checks.Add(("PASS", "Magazine length",
                        $"Gauge length {Replies.Mm(gauge)} mm fits within machine max tool length {Replies.Mm(maxLen)} mm."));
            }
            else if (stickoutMm > maxLen)
            {
                checks.Add(("FAIL", "Magazine length",
                    $"Stickout alone ({Replies.Mm(stickoutMm)} mm) already exceeds machine max tool length {Replies.Mm(maxLen)} mm by {Replies.Mm(stickoutMm - maxLen)} mm."));
            }
            else
            {
                checks.Add(("WARN", "Magazine length",
                    $"Stickout {Replies.Mm(stickoutMm)} mm is within {Replies.Mm(maxLen)} mm. Provide a valid gaugeLengthMm to verify the assembly length."));
            }
        }

        // 5. Magazine diameter envelope
        if (machineMaxToolDiameterMm is { } maxDia)
        {
            double knownDia = Math.Max(cuttingDiameterMm, shankD);
            if (maxHolderDiameterMm is { } holderDia)
                knownDia = Math.Max(knownDia, holderDia);
            if (knownDia > maxDia)
            {
                string part = maxHolderDiameterMm.HasValue ? "Assembly max diameter" : "Cutter or shank diameter";
                checks.Add(("FAIL", "Magazine diameter",
                    $"{part} {Replies.Mm(knownDia)} mm exceeds machine max tool diameter {Replies.Mm(maxDia)} mm by {Replies.Mm(knownDia - maxDia)} mm."));
            }
            else if (maxHolderDiameterMm is null)
                checks.Add(("WARN", "Magazine diameter",
                    $"Cutter and shank fit within {Replies.Mm(maxDia)} mm. Provide maxHolderDiameterMm to verify the assembly diameter."));
            else
                checks.Add(("PASS", "Magazine diameter",
                    $"Assembly max diameter {Replies.Mm(knownDia)} mm fits within machine max tool diameter {Replies.Mm(maxDia)} mm."));
        }

        string overall = checks.Any(c => c.Status == "FAIL") ? "FAIL"
            : checks.Any(c => c.Status == "WARN") ? "WARN"
            : "PASS";

        var sb = new StringBuilder();
        sb.AppendLine($"Assembly Clearance Check: {overall}");
        sb.Append($"Geometry: Ø{Replies.Mm(cuttingDiameterMm)} mm cutter, Ø{Replies.Mm(shankD)} mm shank, stickout {Replies.Mm(stickoutMm)} mm, clamp {Replies.Mm(clampingDepthMm)} mm");
        if (gaugeLengthMm is { } g) sb.Append($", gauge length {Replies.Mm(g)} mm");
        if (maxHolderDiameterMm is { } h) sb.Append($", holder Ø{Replies.Mm(h)} mm");
        sb.AppendLine();
        foreach (var (status, area, detail) in checks)
            sb.AppendLine($"  [{status}] {area}: {detail}");

        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "plan_linked_operations", ReadOnly = true), Description(
        "Plans the ordered sequence of companion machining operations (pre-drilling, countersinking/chamfering, " +
        "roughing, finishing) with exact computed geometry ready to pass directly to find_tools_for_operation; " +
        "a thread starts from its standard tap drill (DIN 336). " +
        "Supports tapping, threadmilling, reaming, pocket, and internal_turning; auto-infers ISO metric coarse pitch for M3–M24.")]
    public string PlanLinkedOperations(
        [Description("Target operation: tapping, threadmilling, reaming, pocket, or internal_turning")] string operation,
        [Description("Nominal feature diameter, mm (thread major D, reamed/bored hole D, or the pocket's width where widthMm is left out)")]
        double diameterMm,
        [Description("Feature depth, mm (optional; defaults to 2*diameterMm for holes/bores or 1*diameterMm for pockets)")]
        double? depthMm = null,
        [Description("Thread pitch, mm (optional for tapping/threadmilling; auto-inferred for ISO coarse M3–M24)")]
        double? pitchMm = null,
        [Description("True for a through hole/bore, false for blind (default false)")] bool throughHole = false,
        [Description("Pocket width, mm (optional, for pocket operation)")] double? widthMm = null,
        [Description("Finished hole tolerance class, e.g. H8 (optional, for reaming; H7 where left out)")] string? tolerance = null,
        [Description("Pocket's smallest inner corner radius in plan, mm; a round pocket's is half its width. Ask the person where the drawing does not say: it is never assumed")]
        double? innerRadiusMm = null)
    {
        if (string.IsNullOrWhiteSpace(operation))
            return "ERROR: operation must be one of tapping, threadmilling, reaming, pocket, internal_turning";
        if (!IsPositive(diameterMm)) return "ERROR: diameterMm must be positive";
        string op = operation.Trim().ToLowerInvariant();
        double depth = depthMm ?? (op == "pocket" ? diameterMm : 2.0 * diameterMm);
        // a value nobody gave is said to be a default: printed bare, it reads as the drawing's
        string depthNote = depthMm is not null ? "" : op == "pocket" ? " (default 1×diameterMm)" : " (default 2×D)";
        if (!IsPositive(depth)) return "ERROR: depthMm must be positive and finite";
        if (pitchMm is { } pm && !IsPositive(pm)) return "ERROR: pitchMm must be positive";
        if (widthMm is { } wm && !IsPositive(wm)) return "ERROR: widthMm must be positive";
        if (innerRadiusMm is { } rm && !IsPositive(rm)) return "ERROR: innerRadiusMm must be positive";
        if (!string.IsNullOrWhiteSpace(tolerance) && !TolerancePattern().IsMatch(tolerance.Trim()))
            return "ERROR: tolerance must be 1–32 alphanumeric/space/hyphen characters (e.g. H7)";

        return op switch
        {
            "tapping" or "threadmilling" => PlanThreading(op == "threadmilling", diameterMm, depth,
                pitchMm, throughHole, depthNote),
            "reaming" => PlanReaming(diameterMm, depth, throughHole, tolerance, depthNote),
            "pocket" => PlanPocket(widthMm ?? diameterMm, depth, innerRadiusMm, depthNote),
            "internal_turning" => PlanInternalTurning(diameterMm, depth, throughHole, depthNote),
            _ => "ERROR: unsupported operation — use tapping, threadmilling, reaming, pocket, or internal_turning",
        };
    }

    private static string PlanThreading(bool isThreadMill, double diameterMm, double depth,
        double? pitchMm, bool throughHole, string depthNote)
    {
        double pitch;
        bool inferredPitch = false;
        if (pitchMm is { } explicitPitch)
        {
            if (explicitPitch >= diameterMm)
                return "ERROR: pitchMm must be smaller than diameterMm";
            pitch = explicitPitch;
        }
        else if (TryInferIsoCoarsePitch(diameterMm, out double inferred))
        {
            pitch = inferred;
            inferredPitch = true;
        }
        else
        {
            return $"ERROR: specify pitchMm for Ø{Replies.Mm(diameterMm)} mm (ISO coarse pitch auto-inference covers standard M3–M24 sizes)";
        }

        double pilotD = TapDrill(diameterMm, pitch);
        if (pilotD <= 0 || pilotD >= diameterMm)
            return "ERROR: diameterMm minus pitchMm must give a positive pilot diameter, smaller than the thread, at 0.05 mm precision";
        double csD = Math.Ceiling((diameterMm + 0.3 * pitch) * 2.0) / 2.0; // crisp 0.5 mm chamfer diameter (M8x1.25 -> 8.5 mm)
        double blindLead = isThreadMill ? Math.Max(1.5, Math.Round(1.5 * pitch, 2)) : Math.Round(3.0 * pitch, 2);
        double pilotDepth = throughHole ? depth : Math.Round(depth + blindLead, 2);
        string bottom = throughHole ? "through" : "blind";
        string drillBottom = throughHole ? "through" : "cylinder";

        var sb = new StringBuilder();
        string label = isThreadMill ? "Thread milling" : "Tapping";
        sb.Append($"{label} plan: M{Replies.Mm(diameterMm)}×{Replies.Mm(pitch)}");
        if (inferredPitch) sb.Append(" (ISO coarse pitch inferred)");
        sb.AppendLine($", {bottom}, thread depth {Replies.Mm(depth)} mm{depthNote}");

        // Step 1: Core drill
        sb.Append($"Step 1 — Core drill: Ø{Replies.Mm(pilotD)} mm to {Replies.Mm(pilotDepth)} mm {drillBottom} depth");
        if (throughHole)
            sb.AppendLine(" (+2 mm breakthrough)");
        else
            sb.AppendLine($" (thread depth {Replies.Mm(depth)} + {Replies.Mm(blindLead)} mm lead/chip allowance)");
        sb.Append("  -> find_tools_for_operation(operation=\"drilling\", diameter=")
            .Append(Replies.Mm(pilotD))
            .Append(", depth=").Append(Replies.Mm(pilotDepth))
            .Append(", bottom=\"").Append(drillBottom).Append("\"");
        if (throughHole) sb.Append(", breakthrough=2");
        sb.AppendLine(")");

        // Step 2: 90° countersink
        sb.AppendLine($"Step 2 — 90° Countersink: Ø{Replies.Mm(csD)} mm chamfer on Ø{Replies.Mm(pilotD)} mm pilot hole");
        sb.Append("  -> find_tools_for_operation(operation=\"countersinking\", diameter=")
            .Append(Replies.Mm(csD))
            .Append(", pilotDiameter=").Append(Replies.Mm(pilotD))
            .AppendLine(", includedAngle=90)");

        // Step 3: Tap or thread mill
        if (isThreadMill)
        {
            sb.AppendLine($"Step 3 — Thread mill: M{Replies.Mm(diameterMm)}×{Replies.Mm(pitch)}, {bottom}, depth {Replies.Mm(depth)} mm");
            sb.Append("  -> find_tools_for_operation(operation=\"threadmilling\", diameter=")
                .Append(Replies.Mm(diameterMm))
                .Append(", pitch=").Append(Replies.Mm(pitch))
                .Append(", depth=").Append(Replies.Mm(depth))
                .Append(", bottom=\"").Append(bottom).Append("\"")
                .Append(", pilotDiameter=").Append(Replies.Mm(pilotD));
            if (!throughHole) sb.Append(", pilotDepth=").Append(Replies.Mm(pilotDepth));
            sb.AppendLine(")");
        }
        else
        {
            sb.AppendLine($"Step 3 — Tap: M{Replies.Mm(diameterMm)}×{Replies.Mm(pitch)}, right-hand, {bottom}, depth {Replies.Mm(depth)} mm");
            sb.Append("  -> find_tools_for_operation(operation=\"tapping\", diameter=")
                .Append(Replies.Mm(diameterMm))
                .Append(", pitch=").Append(Replies.Mm(pitch))
                .Append(", hand=\"right\"")
                .Append(", depth=").Append(Replies.Mm(depth))
                .Append(", bottom=\"").Append(bottom).Append("\"")
                .Append(", pilotDiameter=").Append(Replies.Mm(pilotD));
            if (!throughHole) sb.Append(", pilotDepth=").Append(Replies.Mm(pilotDepth));
            sb.AppendLine(")");
        }

        return sb.ToString().TrimEnd();
    }

    private static string PlanReaming(double diameterMm, double depth, bool throughHole, string? tolerance, string depthNote)
    {
        bool defaultTolerance = string.IsNullOrWhiteSpace(tolerance);
        string tol = defaultTolerance ? "H7" : tolerance!.Trim();
        // 0.2 mm from 4 to 20 mm is what makers publish; the site compares a reamer's published pilot exactly
        double stock = diameterMm switch
        {
            <= 3.0 => 0.1,
            < 4.0 => 0.15,
            <= 20.0 => 0.2,
            <= 25.0 => 0.3,
            _ => 0.4,
        };
        if (diameterMm < 1.0)
            stock = Math.Min(stock, Math.Round(diameterMm * 0.05, 3));
        double pilotD = diameterMm < 1.0
            ? Math.Round(diameterMm - stock, 3)
            : Math.Round(diameterMm - stock, 2);
        if (stock <= 0 || pilotD <= 0 || pilotD >= diameterMm)
            return "ERROR: diameterMm is too small to plan a valid reaming pre-drill allowance";
        double lead = Math.Max(2.0, Math.Round(0.25 * diameterMm, 2));
        double pilotDepth = throughHole ? depth : Math.Round(depth + lead, 2);
        double csD = Math.Round(diameterMm + 0.5, 2);
        string bottom = throughHole ? "through" : "blind";
        string drillBottom = throughHole ? "through" : "cylinder";

        var sb = new StringBuilder();
        sb.AppendLine($"Reaming plan: Ø{Replies.Mm(diameterMm)} {tol}{(defaultTolerance ? " (default)" : "")}, {bottom}, "
                      + $"depth {Replies.Mm(depth)} mm{depthNote}; "
                      + $"reaming allowance {Replies.Mm(stock)} mm on the diameter - check it against the reamer maker's");

        sb.AppendLine($"Step 1 — Pre-drill: Ø{Replies.Mm(pilotD)} mm to {Replies.Mm(pilotDepth)} mm {drillBottom} depth");
        sb.Append("  -> find_tools_for_operation(operation=\"drilling\", diameter=")
            .Append(Replies.Mm(pilotD))
            .Append(", depth=").Append(Replies.Mm(pilotDepth))
            .Append(", bottom=\"").Append(drillBottom).Append("\"");
        if (throughHole) sb.Append(", breakthrough=2");
        sb.AppendLine(")");

        sb.AppendLine($"Step 2 — 90° Lead-in countersink: Ø{Replies.Mm(csD)} mm chamfer on Ø{Replies.Mm(pilotD)} mm pilot hole");
        sb.Append("  -> find_tools_for_operation(operation=\"countersinking\", diameter=")
            .Append(Replies.Mm(csD))
            .Append(", pilotDiameter=").Append(Replies.Mm(pilotD))
            .AppendLine(", includedAngle=90)");

        sb.AppendLine($"Step 3 — Ream: Ø{Replies.Mm(diameterMm)} {tol}, {bottom}, depth {Replies.Mm(depth)} mm");
        sb.Append("  -> find_tools_for_operation(operation=\"reaming\", diameter=")
            .Append(Replies.Mm(diameterMm))
            .Append(", tolerance=\"").Append(tol).Append("\"")
            .Append(", depth=").Append(Replies.Mm(depth))
            .Append(", bottom=\"").Append(bottom).Append("\"")
            .Append(", pilotDiameter=").Append(Replies.Mm(pilotD));
        if (!throughHole) sb.Append(", pilotDepth=").Append(Replies.Mm(pilotDepth));
        sb.AppendLine(")");

        return sb.ToString().TrimEnd();
    }

    private static string PlanPocket(double pocketWidth, double depth, double? innerRadiusMm, string depthNote)
    {
        if (innerRadiusMm > pocketWidth / 2.0 + 1e-9)
            return $"ERROR: innerRadiusMm cannot be larger than half the pocket's width ({Replies.Mm(pocketWidth / 2.0)} mm)";
        double roughPassDepth = Math.Min(depth, Math.Round(Math.Max(0.1, pocketWidth * 0.25), 2));

        var sb = new StringBuilder();
        sb.AppendLine($"Pocket milling plan: width {Replies.Mm(pocketWidth)} mm, depth {Replies.Mm(depth)} mm{depthNote}, inner corner radius "
                      + (innerRadiusMm is { } given ? $"R{Replies.Mm(given)} mm" : "not given") + ", square floor corner assumed");

        int step = 1;
        sb.AppendLine($"Step {step++} — Rough pocket: bulk removal leaving 0.2–0.3 mm wall/floor stock (passDepth {Replies.Mm(roughPassDepth)} mm)");
        sb.Append("  -> find_tools_for_operation(operation=\"pocket\", width=")
            .Append(Replies.Mm(pocketWidth))
            .Append(", depth=").Append(Replies.Mm(depth))
            .Append(", bottomRadius=0, noInsideCorner=true, passDepth=").Append(Replies.Mm(roughPassDepth))
            .AppendLine(")");

        if (innerRadiusMm is not { } innerRadius)
        {
            sb.AppendLine("The corner and finishing steps depend on the pocket's smallest inner corner radius in plan: "
                          + "ask the person for it, then call again with innerRadiusMm.");
            return sb.ToString().TrimEnd();
        }
        double cornerDiameter = 2.0 * innerRadius; // the largest cutter that leaves this corner
        if (pocketWidth > cornerDiameter * 1.4)
        {
            sb.AppendLine($"Step {step++} — Rest-mill corners: clear R{Replies.Mm(innerRadius)} mm inside corners (max cutter Ø{Replies.Mm(cornerDiameter)} mm)");
            sb.Append("  -> find_tools_for_operation(operation=\"pocket\", width=")
                .Append(Replies.Mm(cornerDiameter))
                .Append(", depth=").Append(Replies.Mm(depth))
                .Append(", innerRadius=").Append(Replies.Mm(innerRadius))
                .AppendLine(", bottomRadius=0)");
        }

        sb.AppendLine($"Step {step} — Finish walls & floor: spring/finish pass to final R{Replies.Mm(innerRadius)} mm corner and {Replies.Mm(depth)} mm depth");
        sb.Append("  -> find_tools_for_operation(operation=\"shoulder\", width=")
            .Append(Replies.Mm(cornerDiameter))
            .Append(", depth=").Append(Replies.Mm(depth))
            .Append(", innerRadius=").Append(Replies.Mm(innerRadius))
            .AppendLine(")");

        return sb.ToString().TrimEnd();
    }

    private static string PlanInternalTurning(double diameterMm, double depth, bool throughHole, string depthNote)
    {
        if (diameterMm < 1.0)
            return "ERROR: diameterMm must be at least 1.0 mm for internal_turning";

        // above 40 mm drills come in whole millimetres
        double pilotD = diameterMm switch
        {
            <= 12.0 => Math.Round(diameterMm * 0.75, diameterMm < 4.0 ? 2 : 1),
            <= 30.0 => Math.Round(diameterMm - 4.0, 1),
            <= 46.0 => Math.Round(diameterMm - 6.0, 1),
            _ => Math.Min(LargestDrillMm, Math.Floor(diameterMm - 6.0)),
        };
        // Reserve at most 0.5 mm on diameter, scaling down the allowance for small bores.
        double finishAllowance = Math.Min(0.5, 0.4 * (diameterMm - pilotD));
        double roughTargetD = Math.Round(diameterMm - finishAllowance, 2);
        // TurningFinder checks the radial cut per pass against APMX, independently of axial reach.
        double roughPassDepth = Math.Min(2.0, (roughTargetD - pilotD) / 2.0);
        double finishPassDepth = (diameterMm - roughTargetD) / 2.0;
        if (pilotD <= 0 || pilotD >= roughTargetD || roughTargetD >= diameterMm)
            return "ERROR: diameterMm is too small to plan valid internal_turning roughing and finishing passes";
        double drillDepth = throughHole ? depth : Math.Round(depth + 2.0, 2);
        string drillBottom = throughHole ? "through" : "cylinder";

        var sb = new StringBuilder();
        sb.AppendLine($"Internal turning plan: finished bore Ø{Replies.Mm(diameterMm)} mm, {(throughHole ? "through" : "blind")}, depth {Replies.Mm(depth)} mm{depthNote}");

        sb.AppendLine($"Step 1 — Pre-drill bore: Ø{Replies.Mm(pilotD)} mm to {Replies.Mm(drillDepth)} mm {drillBottom} depth"
                      + (diameterMm - 6.0 > LargestDrillMm ? $" (the drill search is planned up to Ø{Replies.Mm(LargestDrillMm)} mm: the boring bar opens the rest in passes)" : ""));
        sb.Append("  -> find_tools_for_operation(operation=\"drilling\", diameter=")
            .Append(Replies.Mm(pilotD))
            .Append(", depth=").Append(Replies.Mm(drillDepth))
            .Append(", bottom=\"").Append(drillBottom).Append("\"");
        if (throughHole) sb.Append(", breakthrough=2");
        sb.AppendLine(")");

        sb.AppendLine($"Step 2 — Rough internal boring: open Ø{Replies.Mm(pilotD)} mm to Ø{Replies.Mm(roughTargetD)} mm ({Replies.Mm(finishPassDepth)} mm/side finish stock)");
        sb.Append("  -> find_tools_for_operation(operation=\"turning\", side=\"internal\", hand=\"right\", diameter=")
            .Append(Replies.Mm(pilotD))
            .Append(", depth=").Append(Replies.Mm(roughPassDepth))
            .Append(", axialReach=").Append(Replies.Mm(depth))
            .AppendLine(")");

        sb.AppendLine($"Step 3 — Finish internal boring: bore Ø{Replies.Mm(roughTargetD)} mm to final Ø{Replies.Mm(diameterMm)} mm × {Replies.Mm(depth)} mm");
        sb.Append("  -> find_tools_for_operation(operation=\"turning\", side=\"internal\", hand=\"right\", diameter=")
            .Append(Replies.Mm(roughTargetD))
            .Append(", depth=").Append(Replies.Mm(finishPassDepth))
            .Append(", axialReach=").Append(Replies.Mm(depth))
            .AppendLine(")");

        return sb.ToString().TrimEnd();
    }

    /** The drill a metric thread starts from: the standard one, or nominal minus pitch to 0.05 mm where none is listed. */
    private static double TapDrill(double nominal, double pitch)
    {
        foreach (var (d, p, drill) in StandardTapDrills)
            if (Math.Abs(d - nominal) < 1e-6 && Math.Abs(p - pitch) < 1e-6) return drill;
        // six decimals first: 0.7 - 0.175 falls a hair short of 0.525, and a half goes up
        double steps = Math.Round(Math.Round((nominal - pitch) / 0.05, 6), MidpointRounding.AwayFromZero);
        return Math.Round(steps * 0.05, 2);
    }

    private static bool TryInferIsoCoarsePitch(double diameterMm, out double pitch)
    {
        foreach (var (d, p) in IsoCoarsePitches)
        {
            if (Math.Abs(d - diameterMm) < 1e-6)
            {
                pitch = p;
                return true;
            }
        }
        pitch = 0;
        return false;
    }

    private static bool IsPositive(double value) => double.IsFinite(value) && value > 0;

    private static string Fmt(double value, int decimals) =>
        value.ToString("F" + decimals, CultureInfo.InvariantCulture);
}
