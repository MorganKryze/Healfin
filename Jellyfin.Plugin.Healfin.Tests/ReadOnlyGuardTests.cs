using System.Reflection;
using System.Reflection.Emit;
using Xunit;

namespace Jellyfin.Plugin.Healfin.Tests;

/// <summary>
/// Mechanical guard of the read-only rule: reads the IL of every method in the plugin (lambdas and async state machines
/// included) and fails on any call to a method of Jellyfin, EF Core or another library that writes.
/// </summary>
public class ReadOnlyGuardTests
{
    private static readonly string[] Writers =
    [
        "SaveChanges", "ExecuteSql", "ExecuteUpdate", "ExecuteDelete", "UpdateItemAsync", "UpdateToRepositoryAsync",
        "QueueRefresh", "DeleteItem", "SaveUserData",
    ];

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    [Fact]
    public void ThePluginNeverCallsAWriter()
    {
        var plugin = typeof(Plugin).Assembly;
        var hits = CalledMethods(plugin)
            .Where(c => c.Callee.DeclaringType?.Assembly != plugin
                        && Writers.Any(w => c.Callee.Name.StartsWith(w, StringComparison.Ordinal)))
            .Select(c => $"{c.Caller} calls {c.Callee.DeclaringType}.{c.Callee.Name}")
            .Distinct();
        Assert.Empty(hits);
    }

    [Fact]
    public void TheGuardSeesCallsInsideAsyncMethods()
    {
        // ProbeRunner.ExecuteAsync is an async state machine: its calls live in a compiler-generated type.
        var callees = CalledMethods(typeof(Plugin).Assembly).Select(c => c.Callee.Name).ToHashSet();
        Assert.Contains("LoadLatest", callees);
        Assert.Contains("GetUtcNow", callees);
    }

    private static IEnumerable<(string Caller, MethodBase Callee)> CalledMethods(Assembly assembly)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var type in assembly.GetTypes())
        {
            foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
            {
                var il = method.GetMethodBody()?.GetILAsByteArray();
                for (var i = 0; il is not null && i < il.Length;)
                {
                    var op = il[i] == 0xFE ? OpCodesByValue[unchecked((short)(0xFE00 | il[i + 1]))] : OpCodesByValue[il[i]];
                    i += op.Size;
                    if (op.OperandType == OperandType.InlineMethod)
                    {
                        // Unresolvable tokens throw on purpose: a call the guard cannot read must not pass silently.
                        var callee = method.Module.ResolveMethod(
                            BitConverter.ToInt32(il, i),
                            type.IsGenericType ? type.GetGenericArguments() : null,
                            method.IsGenericMethod ? method.GetGenericArguments() : null)!;
                        yield return ($"{type.FullName}.{method.Name}", callee);
                    }

                    i += op.OperandType switch
                    {
                        OperandType.InlineNone => 0,
                        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                        OperandType.InlineVar => 2,
                        OperandType.InlineI8 or OperandType.InlineR => 8,
                        OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, i)),
                        _ => 4,
                    };
                }
            }
        }
    }
}
