using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using Platform.Core;
using Xunit;

namespace Platform.Tests;

/// <summary>
/// An ordinary comparison gives the same answers as FixedTimeEquals, so no test of answers can tell them apart, and measuring
/// time depends on luck. So this reads what the compiler made of each check of a signature, and what it calls.
/// </summary>
public class FixedTimeTests
{
    // By its first byte, and for those that begin with 0xfe by the second.
    static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields().Select(field => (OpCode)field.GetValue(null)!).ToDictionary(code => code.Value);

    [Theory]
    [InlineData(typeof(Signature), nameof(Signature.IsRight))]
    [InlineData(typeof(Delivery), nameof(Delivery.IsSignedBy))]
    public void A_signature_is_compared_in_fixed_time_and_no_other_way(Type type, string method)
    {
        var calls = Calls(type.GetMethod(method)!).ToList();
        Assert.Contains(calls, called => called.DeclaringType == typeof(CryptographicOperations) && called.Name == nameof(CryptographicOperations.FixedTimeEquals));
        // Also none beside it: one that stops at the first wrong byte gives the time away, whatever follows it.
        Assert.DoesNotContain(calls, called => called.Name is "SequenceEqual" or "SequenceCompareTo" or "Equals" or "op_Equality" or "op_Inequality" or "Compare" or "CompareOrdinal" or "StartsWith");
    }

    static IEnumerable<MethodBase> Calls(MethodInfo method)
    {
        var il = method.GetMethodBody()!.GetILAsByteArray()!;
        for (var at = 0; at < il.Length;)
        {
            var code = Codes[il[at] == 0xfe ? (short)(0xfe00 | il[at + 1]) : il[at]];
            at += code.Size;
            if (code.OperandType == OperandType.InlineMethod)
                yield return method.Module.ResolveMethod(BitConverter.ToInt32(il, at), method.DeclaringType!.GetGenericArguments(), null)!;
            at += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, at),
                _ => 4,
            };
        }
    }
}
