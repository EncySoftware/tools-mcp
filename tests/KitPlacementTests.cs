using System.Runtime.Versioning;
using Xunit;

namespace ToolsMcp;

[SupportedOSPlatform("windows")]
public sealed class KitPlacementTests
{
    // Same public fields and value-type nesting as STTypes.TST3DPoint and STTypes.TST3DMatrix.
    private struct Point(double x, double y, double z)
    {
        public double X = x, Y = y, Z = z;
    }

    private struct Matrix
    {
        public Point vX, vY, vZ, vT;
        public double A, B, C, D;
    }

    private sealed class Kit
    {
        public Matrix Plug = new()
        {
            vX = new(1, 0, 0), vY = new(0, 1, 0), vZ = new(0, 0, 1), vT = new(1, 2, 3),
            A = 0, B = 0, C = 0, D = 1
        };
        public Matrix Socket;
        public Point PlugOrigin = new(0.5, 0.5, 1), SocketOrigin = new(0, 0, 0);
        public string? LastComponent, LastSocket;
        public EncyIpc.Handle Handle => new(this, typeof(Kit));

        public Matrix GetPlugMatrix(string id) => Plug;
        public Point GetPlugOrigin(string id) => PlugOrigin;
        public Matrix GetSocketMatrix(string id, string socket) => Socket;
        public Point GetSocketOrigin(string id, string socket) => SocketOrigin;
        public void SetPlugMatrix(string id, Matrix value) => (LastComponent, Plug) = (id, value);
        public void SetPlugOrigin(string id, Point value) => (LastComponent, PlugOrigin) = (id, value);
        public void SetSocketMatrix(string id, string socket, Matrix value) =>
            (LastComponent, LastSocket, Socket) = (id, socket, value);
        public void SetSocketOrigin(string id, string socket, Point value) =>
            (LastComponent, LastSocket, SocketOrigin) = (id, socket, value);
    }

    private static KitMatrix Turned => new([1, 0, 0], [0, 0, 1], [0, -1, 0], [-2, 0, 40]);

    [Theory]
    [InlineData(null)]
    [InlineData("Socket-2")]
    public void MovingAConnectorPreservesItsOriginAndAxisOrder(string? socket)
    {
        var kit = new Kit();
        KitPlacement.Set(kit.Handle, "adapter", socket, Turned, null);
        Assert.Equal("adapter", kit.LastComponent);
        Assert.Equal(socket, kit.LastSocket);
        var written = socket == null ? kit.Plug : kit.Socket;
        Assert.Equal((0d, 0d, 0d, 1d), (written.A, written.B, written.C, written.D));
        Assert.Equal(1, written.vY.Z);
        Assert.Equal(-1, written.vZ.Y);
        Assert.Equal((-2d, 0d, 40d), (written.vT.X, written.vT.Y, written.vT.Z));
        var read = KitPlacement.Read(kit.Handle, "adapter", socket);
        Assert.True(read.Matches(Turned, null));
        Assert.True(read.Matches(null, socket == null ? [0.5, 0.5, 1] : [0, 0, 0]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Socket-2")]
    public void ChangingTheOriginLeavesTheMatrixAlone(string? socket)
    {
        var kit = new Kit();
        kit.Socket = kit.Plug;
        KitPlacement.Set(kit.Handle, "adapter", socket, null, [0, 1, 0.5]);
        Assert.Equal("adapter", kit.LastComponent);
        Assert.Equal(socket, kit.LastSocket);
        var written = socket == null ? kit.PlugOrigin : kit.SocketOrigin;
        Assert.Equal((0d, 1d, 0.5), (written.X, written.Y, written.Z));
        var read = KitPlacement.Read(kit.Handle, "adapter", socket);
        Assert.True(read.Matches(null, [0, 1, 0.5]));
        Assert.True(read.Matches(new([1, 0, 0], [0, 1, 0], [0, 0, 1], [1, 2, 3]), null));
    }

    [Fact]
    public void RefusesInvalidChangesBeforeCallingEncy()
    {
        var kit = new Kit();
        void Refused(KitMatrix? matrix, double[]? origin) =>
            Assert.Throws<ArgumentException>(() => KitPlacement.Set(kit.Handle, "mill", null, matrix, origin));
        Refused(null, null);
        Refused(Turned, [0, 0, 1]);
        Refused(null, [0, 1]);
        Refused(null, [0, 0.3, 1]);
        Refused(null, [0, double.NaN, 1]);
        Refused(Turned with { XAxis = null! }, null);
        Refused(Turned with { YAxis = [0, 0, double.PositiveInfinity] }, null);
        Refused(Turned with { ZAxis = [0, -1, 0, 0] }, null);
        Refused(Turned with { TranslationMm = [0, double.NaN, 100] }, null);
        Refused(Turned with { XAxis = [2, 0, 0], ZAxis = [0, -0.5, 0] }, null); // determinant one, scaled
        Refused(Turned with { YAxis = [0.0001, 0, 1] }, null); // skew within the length tolerance
        Refused(Turned with { ZAxis = [0, 1, 0] }, null); // reflection
        Assert.Throws<ArgumentException>(() => KitPlacement.Set(kit.Handle, "mill", "", Turned, null));
        Assert.Null(kit.LastComponent);
    }

    [Fact]
    public void ComparesOnlyTheRequestedValueAfterSaving()
    {
        var read = new KitPlacement(Turned, [0, 0.5, 1]);
        Assert.True(read.Matches(Turned with { XAxis = [1, 0, 5e-7], TranslationMm = [-2, 0, 40.00005] }, null));
        Assert.False(read.Matches(Turned with { XAxis = [1, 0, 5e-6] }, null));
        Assert.False(read.Matches(Turned with { TranslationMm = [-2, 0, 40.0005] }, null));
        Assert.False(read.Matches(null, [0, 0.5, 0]));
        Assert.False(read.Matches(null, [0, 0.5]));
        Assert.False(read.Matches(null, null));
    }

    [Fact]
    public void ReportsUnsupportedInteropAndNonFiniteReads()
    {
        var old = new EncyIpc.Handle(new object(), typeof(object));
        Assert.Throws<NotSupportedException>(() => KitPlacement.Read(old, "adapter", null));
        Assert.Throws<NotSupportedException>(() => KitPlacement.Set(old, "adapter", null, Turned, null));
        var kit = new Kit { PlugOrigin = new(0, double.NaN, 1) };
        Assert.Throws<InvalidOperationException>(() => KitPlacement.Read(kit.Handle, "adapter", null));
    }
}
