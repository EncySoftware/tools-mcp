using System.Reflection;
using System.Runtime.Versioning;

namespace ToolsMcp;

/// <summary>Connector axes and translation in component coordinates, in millimetres even in an imperial project.</summary>
public sealed record KitMatrix(double[] XAxis, double[] YAxis, double[] ZAxis, double[] TranslationMm);

/// <summary>Origin locates the connector along each connection axis as a fraction of its extent.</summary>
public sealed record KitPlacement(KitMatrix Matrix, double[] Origin)
{
    private const double Tolerance = 1e-6;
    private const double TranslationToleranceMm = 1e-4;

    internal static void Validate(KitMatrix? matrix, double[]? origin)
    {
        if ((matrix is null) == (origin is null))
            throw new ArgumentException("Supply exactly one of matrix and origin.");
        if (matrix is null)
        {
            if (origin is not { Length: 3 } || origin.Any(n => n is not (0 or 0.5 or 1)))
                throw new ArgumentException("Origin must have three coordinates, each 0, 0.5 or 1.");
            return;
        }

        static GeometryPoint Vector(double[] v, string name)
        {
            if (v is not { Length: 3 } || !v.All(double.IsFinite))
                throw new ArgumentException($"{name} must have three finite coordinates.");
            return new(v[0], v[1], v[2]);
        }

        var x = Vector(matrix.XAxis, nameof(matrix.XAxis));
        var y = Vector(matrix.YAxis, nameof(matrix.YAxis));
        var z = Vector(matrix.ZAxis, nameof(matrix.ZAxis));
        Vector(matrix.TranslationMm, nameof(matrix.TranslationMm));
        // Same tests on squared lengths, dot products and determinant as ENCY's RigidMatrix.
        if (Math.Abs(x.Dot(x) - 1) > Tolerance || Math.Abs(y.Dot(y) - 1) > Tolerance ||
            Math.Abs(z.Dot(z) - 1) > Tolerance || Math.Abs(x.Dot(y)) > Tolerance ||
            Math.Abs(x.Dot(z)) > Tolerance || Math.Abs(y.Dot(z)) > Tolerance ||
            Math.Abs(x.Cross(y).Dot(z) - 1) > Tolerance)
            throw new ArgumentException("The matrix must be rigid with orthonormal, right-handed axes.");
    }

    internal bool Matches(KitMatrix? matrix, double[]? origin)
    {
        static bool Near(double[] a, double[] b, double tolerance = Tolerance) =>
            a is { Length: 3 } && b is { Length: 3 } &&
            Math.Abs(a[0] - b[0]) <= tolerance && Math.Abs(a[1] - b[1]) <= tolerance &&
            Math.Abs(a[2] - b[2]) <= tolerance;

        if (matrix is null) return origin is not null && Near(Origin, origin);
        return origin is null && Near(Matrix.XAxis, matrix.XAxis) && Near(Matrix.YAxis, matrix.YAxis)
            && Near(Matrix.ZAxis, matrix.ZAxis) && Near(Matrix.TranslationMm, matrix.TranslationMm, TranslationToleranceMm);
    }

    private static object?[] Address(string componentId, string? socketId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(componentId);
        if (socketId is null) return [componentId];
        ArgumentException.ThrowIfNullOrWhiteSpace(socketId);
        return [componentId, socketId];
    }

    private static FieldInfo Field(Type type, string name) => type.GetField(name)
        ?? throw new NotSupportedException($"Installed ENCY does not expose {type.Name}.{name}.");

    [SupportedOSPlatform("windows")]
    internal static KitPlacement Read(EncyIpc.Handle kit, string componentId, string? socketId)
    {
        var address = Address(componentId, socketId);
        var getter = socketId is null ? "GetPlug" : "GetSocket";
        var matrix = kit.Object(getter + "Matrix", address).Value!;
        var origin = kit.Object(getter + "Origin", address).Value!;

        static double[] Point(object value)
        {
            double Number(string key) => Field(value.GetType(), key).GetValue(value) is double n && double.IsFinite(n)
                ? n : throw new InvalidOperationException($"ENCY returned an invalid connector coordinate {key}.");
            return [Number("X"), Number("Y"), Number("Z")];
        }

        double[] Column(string name) => Point(Field(matrix.GetType(), name).GetValue(matrix)!);
        return new(new(Column("vX"), Column("vY"), Column("vZ"), Column("vT")), Point(origin));
    }

    [SupportedOSPlatform("windows")]
    internal static void Set(EncyIpc.Handle kit, string componentId, string? socketId, KitMatrix? matrix, double[]? origin)
    {
        Validate(matrix, origin);
        var address = Address(componentId, socketId);
        var setter = (socketId is null ? "SetPlug" : "SetSocket") + (matrix is null ? "Origin" : "Matrix");
        // The value precedes the optional ref TExecuteContext. Use the installed interop's own boxed structs.
        var type = kit.Type.GetMethod(setter)?.GetParameters().ElementAtOrDefault(address.Length)?.ParameterType
            ?? throw new NotSupportedException($"Installed ENCY does not expose {kit.Type.Name}.{setter}.");

        static object Point(Type type, double[] coordinates)
        {
            var value = Activator.CreateInstance(type)!;
            Field(type, "X").SetValue(value, coordinates[0]);
            Field(type, "Y").SetValue(value, coordinates[1]);
            Field(type, "Z").SetValue(value, coordinates[2]);
            return value;
        }

        if (matrix is null)
        {
            kit.Call(setter, [.. address, Point(type, origin!)]);
            return;
        }
        var transform = Activator.CreateInstance(type)!;
        void SetColumn(string name, double[] coordinates)
        {
            var field = Field(type, name);
            field.SetValue(transform, Point(field.FieldType, coordinates));
        }
        SetColumn("vX", matrix.XAxis);
        SetColumn("vY", matrix.YAxis);
        SetColumn("vZ", matrix.ZAxis);
        SetColumn("vT", matrix.TranslationMm);
        Field(type, "D").SetValue(transform, 1d); // A, B and C are zero in the default struct.
        kit.Call(setter, [.. address, transform]);
    }
}
