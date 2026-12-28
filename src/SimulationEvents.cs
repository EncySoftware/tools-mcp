using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Runtime.Versioning;
using System.Text.Json.Serialization;

namespace ToolsMcp;

internal sealed record CollisionBody(string? Kind, string? Id, string? Caption);
internal sealed record CollisionSample(string? OperationId, int? NodeIndex, CollisionBody? Body1, CollisionBody? Body2);
internal sealed record SimulationEvents(string Status, string? StopReason, int? CollisionCount,
    IReadOnlyList<CollisionSample> Samples, bool Truncated, bool UnregisterFailed)
{
    [JsonIgnore]
    internal bool Finished => Status == "complete";
}

[SupportedOSPlatform("windows")]
internal static partial class EncyIpc
{
    /// <summary>
    /// CAMIPC waits for each callback during the blocking FastSimulateAllOperations call. Calling back into CAM
    /// for the operation or node at that point would deadlock. Keep only a bounded sample until the run returns.
    /// </summary>
    internal sealed class SimulationObserver
    {
        internal const int SampleLimit = 32;
        private readonly string _id = "ToolsMcp-" + Guid.NewGuid().ToString("N");
        private readonly object?[] _pairs = new object?[SampleLimit];
        private readonly TaskCompletionSource<string?> _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started, _count, _invalid;

        private void Receive(string method, string id, object? value)
        {
            // TCamIpcSimulator.GetEventHandlerIdent prefixes the external id with the simulator instance.
            if (id != _id && id?.EndsWith(" " + _id, StringComparison.Ordinal) != true) return;
            if (method == "SimulatorStarted")
            {
                if (Interlocked.Increment(ref _started) != 1) Interlocked.Exchange(ref _invalid, 1);
                return;
            }
            if (Volatile.Read(ref _started) != 1 || _stop.Task.IsCompleted) Interlocked.Exchange(ref _invalid, 1);
            if (method == "SimulatorStoppedWithReason") _stop.TrySetResult(value?.ToString());
            else
            {
                int index = Interlocked.Increment(ref _count) - 1;
                if ((uint)index < SampleLimit) _pairs[index] = value;
            }
        }

        internal SimulationEvents Run(Handle app, Handle simulator, Action simulate, TimeSpan? waitForStop = null)
        {
            var pair = simulator.Type.Assembly.GetType("CAMIPC.Simulator.ICamIpcSimulatorCollision");
            string status = "unavailable";
            bool attempted = false, registered = false, unregisterFailed = false;
            object? handler = null, listener = null;
            try
            {
                if (pair != null && simulator.Type.GetMethod("RegisterHandler") is { } register
                    && simulator.Type.GetMethod("UnregisterHandler") != null)
                {
                    status = "registrationFailed";
                    try
                    {
                        handler = CreateHandler(register, Receive);
                        listener = app.Object("GetDefaultListener").Value;
                        attempted = true;
                        simulator.Call("RegisterHandler", [_id, handler, listener]);
                        registered = true;
                    }
                    catch (Exception) { /* optional on older installations; still collect the operation flags */ }
                }
                simulate();
                // The stop notification may still be on its way when the blocking IPC call returns.
                if (registered)
                {
                    bool stopped = _stop.Task.Wait(waitForStop ?? TimeSpan.FromMinutes(1));
                    status = !stopped || _invalid != 0 || _started != 1 ? "incomplete"
                        : _stop.Task.Result == "cssrFinished" ? "complete" : "stoppedEarly";
                }
            }
            finally
            {
                // A failed IPC reply may still have installed the handler on the other side.
                if (attempted)
                {
                    try { simulator.Call("UnregisterHandler", [_id]); }
                    catch (Exception) { unregisterFailed = true; } // the console process closes after this run
                }
                GC.KeepAlive(handler);
                GC.KeepAlive(listener);
            }
            if (!registered) return new(status, null, null, [], false, unregisterFailed);
            if (_invalid != 0) status = "incomplete";
            var samples = _pairs.Take(Math.Min(_count, SampleLimit)).Select(p => ReadPair(new Handle(p, pair!))).ToList();
            return new(status, _stop.Task.IsCompletedSuccessfully ? _stop.Task.Result : null,
                status != "complete" && _count == 0 ? null : _count, samples, _count > SampleLimit, unregisterFailed);
        }

        // A missing object or a failed lookup must not erase the collision or its other body.
        private static CollisionSample ReadPair(Handle pair)
        {
            string? operationId = null;
            int? index = null;
            try
            {
                var operation = pair.Object("get_Operation");
                operationId = operation.Text("GetId");
                int at = operation.Object("get_McdTree").Count("IndexOfNode", pair.Object("get_Node").Value);
                if (at >= 0) index = at;
            }
            catch (Exception) { }
            return new(operationId, index, Body("get_Body1"), Body("get_Body2"));

            CollisionBody? Body(string getter)
            {
                try
                {
                    var body = pair.Object(getter);
                    return new(body.Call("get_Kind", []).Value?.ToString(), body.Text("get_Id"), body.Text("get_Caption"));
                }
                catch (Exception) { return null; }
            }
        }

        /// <summary>
        /// A single COM object must implement all four installed interfaces. Bind only the callbacks named here,
        /// with their exact imported signatures. No files are generated or loaded from the project.
        /// </summary>
        internal static object CreateHandler(MethodInfo register, Action<string, string, object?> receive)
        {
            var sdk = register.DeclaringType!.Assembly;
            using var scope = AssemblyLoadContext.EnterContextualReflection(sdk);
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new("ToolsMcp.SimulationCallbacks"), AssemblyBuilderAccess.Run);
            var type = assembly.DefineDynamicModule("Callbacks").DefineType("SimulationCallbacks",
                TypeAttributes.Public | TypeAttributes.Sealed);
            type.SetCustomAttribute(new CustomAttributeBuilder(typeof(ComVisibleAttribute).GetConstructor([typeof(bool)])!, [true]));
            type.SetCustomAttribute(new CustomAttributeBuilder(typeof(ClassInterfaceAttribute).GetConstructor([typeof(ClassInterfaceType)])!,
                [ClassInterfaceType.None]));
            var callback = type.DefineField("Receive", receive.GetType(), FieldAttributes.Public);
            Implement(register.GetParameters()[1].ParameterType, "GetTimeOut");
            foreach (string name in new[] { "SimulatorStarted", "SimulatorCollisionFound", "SimulatorStoppedWithReason" })
                Implement(sdk.GetType("CAMIPC.Simulator.ICamIpcHandler" + name, throwOnError: true)!, name);
            var generated = type.CreateType()!;
            var handler = Activator.CreateInstance(generated)!;
            generated.GetField(callback.Name)!.SetValue(handler, receive);
            return handler;

            void Implement(Type contract, string name)
            {
                var method = contract.GetMethod(name) ?? throw new MissingMethodException(name);
                var parameters = method.GetParameters().Select(p => p.ParameterType).ToArray();
                bool timeout = name == "GetTimeOut";
                if (!contract.IsInterface || parameters.Length != (timeout || name == "SimulatorStarted" ? 1 : 2)
                    || parameters[0] != typeof(string) || method.ReturnType != (timeout ? typeof(int) : typeof(void))
                    || (name == "SimulatorStoppedWithReason" && !parameters[1].IsEnum)
                    || (name == "SimulatorCollisionFound" && !parameters[1].IsInterface))
                    throw new NotSupportedException(name);
                type.AddInterfaceImplementation(contract);
                var impl = type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final,
                    method.ReturnType, parameters);
                var il = impl.GetILGenerator();
                if (timeout) il.Emit(OpCodes.Ldc_I4, 30000); // non-negative means synchronous
                else
                {
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, callback);
                    il.Emit(OpCodes.Ldstr, name);
                    il.Emit(OpCodes.Ldarg_1);
                    if (parameters.Length == 1) il.Emit(OpCodes.Ldnull);
                    else
                    {
                        il.Emit(OpCodes.Ldarg_2);
                        if (parameters[1].IsEnum) il.Emit(OpCodes.Box, parameters[1]);
                    }
                    il.Emit(OpCodes.Callvirt, receive.GetType().GetMethod("Invoke")!);
                }
                il.Emit(OpCodes.Ret);
                type.DefineMethodOverride(impl, method);
            }
        }
    }
}
