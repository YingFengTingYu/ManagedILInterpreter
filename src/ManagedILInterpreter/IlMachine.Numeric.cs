using System.Numerics;
using Mono.Cecil.Cil;

namespace ManagedILInterpreter
{
    internal static partial class IlMachine
    {
        private sealed partial class Frame
        {
            private static bool True(object? value) => value switch
            {
                null => false,
                int x => x != 0,
                long x => x != 0,
                nint x => x != 0,
                VmWideNative x => x.Bits != 0,
                bool x => x,
                _ => true
            };

            private static long Bits(object? value) => value switch
            {
                GuestEnum item => Bits(item.Value),
                int x => x,
                uint x => x,
                long x => x,
                ulong x => unchecked((long)x),
                nint x => x,
                nuint x => unchecked((long)x),
                VmWideNative x => x.Bits,
                byte x => x,
                sbyte x => x,
                char x => x,
                short x => x,
                ushort x => x,
                bool x => x ? 1 : 0,
                _ => throw new VmFaultException("Expected an integer on the evaluation stack.")
            };

            private ulong Unsigned(object? value, bool extendSignedNative = false) => value switch
            {
                int x => !extendSignedNative ? unchecked((uint)x) :
                    Vm.HasWideNativeIntegers ? unchecked((ulong)x) : unchecked((nuint)x),
                nint x => Vm.HasWideNativeIntegers ? unchecked((ulong)(long)x) : unchecked((nuint)x),
                _ => unchecked((ulong)Bits(value))
            };

            private static double Float(object? value) => value switch
            {
                float x => x,
                double x => x,
                _ => Bits(value)
            };

            private bool Compare(Code code, object? left, object? right)
            {
                bool unordered = code is Code.Bne_Un or Code.Bne_Un_S or Code.Clt_Un or Code.Cgt_Un or
                    Code.Blt_Un or Code.Blt_Un_S or Code.Bgt_Un or Code.Bgt_Un_S or
                    Code.Ble_Un or Code.Ble_Un_S or Code.Bge_Un or Code.Bge_Un_S;
                int order;
                if (left is VmReference aRef && right is VmReference bRef)
                {
                    if (aRef.SameLocation(bRef))
                    {
                        order = 0;
                    }
                    else if (aRef.Owner is Array && ReferenceEquals(aRef.Owner, bRef.Owner) &&
                                            aRef.Location is int aIndex && bRef.Location is int bIndex)
                    {
                        order = aIndex.CompareTo(bIndex);
                    }
                    else if (code is Code.Ceq or Code.Beq or Code.Beq_S or Code.Bne_Un or Code.Bne_Un_S)
                    {
                        order = 1;
                    }
                    else
                    {
                        throw Invalid("Cannot order unrelated managed addresses");
                    }
                }
                else if (left is VmReference or VmPointer && right is VmReference or VmPointer)
                {
                    var a = Vm.AsPointer(left);
                    var b = Vm.AsPointer(right);
                    if (!a.SameRegion(b) && code is not (Code.Ceq or Code.Beq or Code.Beq_S or Code.Bne_Un or Code.Bne_Un_S))
                    {
                        throw Invalid("Cannot order unrelated guest addresses");
                    }

                    order = a.SameRegion(b) ? a.Offset.CompareTo(b.Offset) : 1;
                }
                else if (left is VmReference or VmPointer or VmFunction && right is nint zero && zero == 0)
                {
                    order = 1;
                }
                else if (right is VmReference or VmPointer or VmFunction && left is nint nullPointer && nullPointer == 0)
                {
                    order = -1;
                }
                else if (left is VmPointer { Owner: VmMemoryBlock leftBlock } lp && right is nint rn)
                {
                    ulong address = Vm.BlockAddress(leftBlock, lp);
                    order = unordered ? address.CompareTo((ulong)(nuint)rn) : unchecked((nint)address).CompareTo(rn);
                }
                else if (right is VmPointer { Owner: VmMemoryBlock rightBlock } rp && left is nint ln)
                {
                    ulong address = Vm.BlockAddress(rightBlock, rp);
                    order = unordered ? ((ulong)(nuint)ln).CompareTo(address) : ln.CompareTo(unchecked((nint)address));
                }
                else if (left is VmFunction aPointer && right is VmFunction bPointer)
                {
                    order = string.CompareOrdinal(aPointer.Identity, bPointer.Identity);
                }
                else if (left is float or double || right is float or double)
                {
                    double a = Float(left), b = Float(right);
                    if (double.IsNaN(a) || double.IsNaN(b))
                    {
                        return unordered;
                    }

                    order = a.CompareTo(b);
                }
                else if (left is int or long or nint or VmWideNative && right is int or long or nint or VmWideNative)
                {
                    // CoreCLR sign-extends int32 before cgt.un/clt.un against native int.
                    // The unsigned conditional branches zero-extend int32 instead.
                    bool extendSignedNative = code is (Code.Cgt_Un or Code.Clt_Un) &&
                        (left is nint or VmWideNative || right is nint or VmWideNative);
                    order = unordered ? Unsigned(left, extendSignedNative).CompareTo(Unsigned(right, extendSignedNative)) :
                        Bits(left).CompareTo(Bits(right));
                }
                else
                {
                    // cgt.un is also emitted by C# for object != null.
                    var a = Unwrap(left);
                    var b = Unwrap(right);
                    order = ReferenceEquals(a, b) ? 0 : a is null ? -1 : 1;
                }
                return code switch
                {
                    Code.Ceq or Code.Beq or Code.Beq_S => order == 0,
                    Code.Bne_Un or Code.Bne_Un_S => order != 0,
                    Code.Clt or Code.Clt_Un or Code.Blt or Code.Blt_S or Code.Blt_Un or Code.Blt_Un_S => order < 0,
                    Code.Cgt or Code.Cgt_Un or Code.Bgt or Code.Bgt_S or Code.Bgt_Un or Code.Bgt_Un_S => order > 0,
                    Code.Ble or Code.Ble_S or Code.Ble_Un or Code.Ble_Un_S => order <= 0,
                    Code.Bge or Code.Bge_S or Code.Bge_Un or Code.Bge_Un_S => order >= 0,
                    _ => throw new VmFaultException($"Invalid comparison '{code}'.")
                };
            }

            private void NumericInstruction(Code code)
            {
                switch (code)
                {
                    case Code.Add:
                    case Code.Add_Ovf:
                    case Code.Add_Ovf_Un:
                    case Code.Sub:
                    case Code.Sub_Ovf:
                    case Code.Sub_Ovf_Un:
                    case Code.Mul:
                    case Code.Mul_Ovf:
                    case Code.Mul_Ovf_Un:
                    case Code.Div:
                    case Code.Div_Un:
                    case Code.Rem:
                    case Code.Rem_Un:
                    case Code.And:
                    case Code.Or:
                    case Code.Xor:
                    case Code.Shl:
                    case Code.Shr:
                    case Code.Shr_Un:
                        {
                            var right = Pop();
                            var left = Pop();
                            if (left is VmPointer or VmReference || right is VmPointer or VmReference)
                            {
                                stack.Push(PointerArithmetic(code, left, right));
                            }
                            else if (left is float or double || right is float or double)
                            {
                                double a = Float(left), b = Float(right);
                                double answer = code switch
                                {
                                    Code.Add => a + b,
                                    Code.Sub => a - b,
                                    Code.Mul => a * b,
                                    Code.Div => a / b,
                                    Code.Rem => a % b,
                                    _ => throw Invalid($"Invalid floating point operation {code}")
                                };
                                if (left is float && right is float)
                                {
                                    stack.Push((float)answer);
                                }
                                else
                                {
                                    stack.Push(answer);
                                }
                            }
                            else if (left is long)
                            {
                                stack.Push(Binary<long, ulong>(code, Bits(left), Bits(right)));
                            }
                            else if (left is nint or VmWideNative ||
                                right is nint or VmWideNative && code is not (Code.Shl or Code.Shr or Code.Shr_Un))
                            {
                                // Checked unsigned arithmetic widens int32 as unsigned in CoreCLR.
                                // LeanCLR's Mono interpreter widens as signed for these operations.
                                bool zeroExtend = !Vm.Profile.MonoCompatibility &&
                                    code is (Code.Add_Ovf_Un or Code.Sub_Ovf_Un or Code.Mul_Ovf_Un);
                                long Promote(object? value) => zeroExtend ? unchecked((long)Unsigned(value)) : Bits(value);
                                long a = Promote(left), b = Promote(right);
                                stack.Push(Vm.HasWideNativeIntegers
                                    ? Vm.NativeInteger(Binary<long, ulong>(code, a, b), unsigned: false)
                                    : (object)Binary<nint, nuint>(code, (nint)a, (nint)b));
                            }
                            else
                            {
                                stack.Push(Binary<int, uint>(code, (int)Bits(left), (int)Bits(right)));
                            }

                            return;
                        }
                    case Code.Neg:
                    case Code.Not:
                        {
                            var value = Pop();
                            switch (value)
                            {
                                case float f when code == Code.Neg: stack.Push(-f); break;
                                case double d when code == Code.Neg: stack.Push(-d); break;
                                case int i: stack.Push(code == Code.Neg ? -i : ~i); break;
                                case long l: stack.Push(code == Code.Neg ? -l : ~l); break;
                                case nint or VmWideNative:
                                    long bits = Bits(value);
                                    stack.Push(Vm.NativeInteger(code == Code.Neg ? -bits : ~bits, unsigned: false));
                                    break;
                                default: throw Invalid($"Invalid {code} operand");
                            }
                            return;
                        }
                    case Code.Ckfinite:
                        {
                            var value = Pop();
                            if (!double.IsFinite(Float(value)))
                            {
                                throw new ArithmeticException("Non-finite floating point value.");
                            }

                            stack.Push(value); return;
                        }
                    case Code.Conv_R4:
                        {
                            var value = Pop();
                            // A 64-bit integer can round twice if it passes through double.
                            stack.Push(value switch
                            {
                                float f => f,
                                double d => (float)d,
                                _ => (float)Bits(value)
                            });
                            return;
                        }
                    case Code.Conv_R8: stack.Push(Float(Pop())); return;
                    case Code.Conv_R_Un:
                        {
                            var value = Unsigned(Pop());
                            // CoreCLR treats the adjacent conv.r.un / conv.r4 sequence as
                            // a direct unsigned conversion to single precision.
                            if (next?.OpCode.Code == Code.Conv_R4)
                            {
                                stack.Push((float)value);
                            }
                            else
                            {
                                stack.Push((double)value);
                            }
                            return;
                        }
                    case Code.Conv_I1: case Code.Conv_Ovf_I1: case Code.Conv_Ovf_I1_Un: ConvertInteger<sbyte>(code); return;
                    case Code.Conv_U1: case Code.Conv_Ovf_U1: case Code.Conv_Ovf_U1_Un: ConvertInteger<byte>(code); return;
                    case Code.Conv_I2: case Code.Conv_Ovf_I2: case Code.Conv_Ovf_I2_Un: ConvertInteger<short>(code); return;
                    case Code.Conv_U2: case Code.Conv_Ovf_U2: case Code.Conv_Ovf_U2_Un: ConvertInteger<ushort>(code); return;
                    case Code.Conv_I4: case Code.Conv_Ovf_I4: case Code.Conv_Ovf_I4_Un: ConvertInteger<int>(code); return;
                    case Code.Conv_U4: case Code.Conv_Ovf_U4: case Code.Conv_Ovf_U4_Un: ConvertInteger<uint>(code); return;
                    case Code.Conv_I8: case Code.Conv_Ovf_I8: case Code.Conv_Ovf_I8_Un: ConvertInteger<long>(code); return;
                    case Code.Conv_U8: case Code.Conv_Ovf_U8: case Code.Conv_Ovf_U8_Un: ConvertInteger<ulong>(code); return;
                    case Code.Conv_I: case Code.Conv_Ovf_I: case Code.Conv_Ovf_I_Un:
                        if (Vm.HasWideNativeIntegers) ConvertInteger<long>(code, wideNative: true);
                        else ConvertInteger<nint>(code);
                        return;
                    case Code.Conv_U: case Code.Conv_Ovf_U: case Code.Conv_Ovf_U_Un:
                        if (Vm.HasWideNativeIntegers) ConvertInteger<ulong>(code, wideNative: true);
                        else ConvertInteger<nuint>(code);
                        return;
                    default: throw Invalid($"Unsupported or unsafe IL opcode {code}");
                }
            }

            private static T Binary<T, U>(Code code, T a, T b)
                where T : IBinaryInteger<T> where U : IBinaryInteger<U>, IUnsignedNumber<U>
            {
                return code switch
                {
                    Code.Add => a + b,
                    Code.Sub => a - b,
                    Code.Mul => a * b,
                    Code.Add_Ovf => checked(a + b),
                    Code.Sub_Ovf => checked(a - b),
                    Code.Mul_Ovf => checked(a * b),
                    Code.Add_Ovf_Un => T.CreateTruncating(checked(U.CreateTruncating(a) + U.CreateTruncating(b))),
                    Code.Sub_Ovf_Un => T.CreateTruncating(checked(U.CreateTruncating(a) - U.CreateTruncating(b))),
                    Code.Mul_Ovf_Un => T.CreateTruncating(checked(U.CreateTruncating(a) * U.CreateTruncating(b))),
                    Code.Div => a / b,
                    Code.Rem => a % b,
                    Code.Div_Un => T.CreateTruncating(U.CreateTruncating(a) / U.CreateTruncating(b)),
                    Code.Rem_Un => T.CreateTruncating(U.CreateTruncating(a) % U.CreateTruncating(b)),
                    Code.And => a & b,
                    Code.Or => a | b,
                    Code.Xor => a ^ b,
                    Code.Shl => a << int.CreateTruncating(b),
                    Code.Shr => a >> int.CreateTruncating(b),
                    Code.Shr_Un => a >>> int.CreateTruncating(b),
                    _ => throw new VmFaultException($"Invalid integer opcode '{code}'.")
                };
            }

            private void ConvertInteger<T>(Code code, bool wideNative = false) where T : IBinaryInteger<T>
            {
                var input = Pop();
                if (input is string text && code is Code.Conv_I or Code.Conv_U)
                {
                    stack.Push(Vm.StringData(text).Add(-Vm.StringDataOffset));
                    return;
                }
                if (input == null && code is Code.Conv_I or Code.Conv_U)
                {
                    stack.Push((nint)0);
                    return;
                }
                if (input is VmReference or VmPointer or VmFunction && code is Code.Conv_I or Code.Conv_U)
                {
                    stack.Push(input);
                    return;
                }
                if (input is VmPointer { SymbolicId: { } id } pointer)
                    input = checked(id + (nint)pointer.Offset);
                else if (input is VmPointer { Owner: VmMemoryBlock block } memory)
                    input = unchecked((nint)Vm.BlockAddress(block, memory));
                bool overflow = code is not (Code.Conv_I1 or Code.Conv_U1 or Code.Conv_I2 or Code.Conv_U2
                    or Code.Conv_I4 or Code.Conv_U4 or Code.Conv_I8 or Code.Conv_U8 or Code.Conv_I or Code.Conv_U);
                bool unsigned = code is Code.Conv_U8 or Code.Conv_U or Code.Conv_Ovf_I1_Un or Code.Conv_Ovf_U1_Un
                    or Code.Conv_Ovf_I2_Un or Code.Conv_Ovf_U2_Un or Code.Conv_Ovf_I4_Un or Code.Conv_Ovf_U4_Un
                    or Code.Conv_Ovf_I8_Un or Code.Conv_Ovf_U8_Un or Code.Conv_Ovf_I_Un or Code.Conv_Ovf_U_Un;
                T result;
                if (input is float or double)
                {
                    double number = Float(input);
                    if (!overflow)
                    {
                        // The narrow CIL conversions emit a floating-point to integer
                        // conversion followed by narrowing; generic math saturates earlier.
                        switch (code)
                        {
                            case Code.Conv_I1: stack.Push((int)(sbyte)number); return;
                            case Code.Conv_U1: stack.Push((int)(byte)number); return;
                            case Code.Conv_I2: stack.Push((int)(short)number); return;
                            case Code.Conv_U2: stack.Push((int)(ushort)number); return;
                        }
                    }
                    if (Vm.Profile.MonoCompatibility && code is Code.Conv_U4 or Code.Conv_U8 or Code.Conv_U)
                    {
                        bool wide = code == Code.Conv_U8 || code == Code.Conv_U && IntPtr.Size == 8;
                        result = T.CreateTruncating(MonoUnsignedFloatBits(number, wide));
                    }
                    else
                    {
                        result = overflow ? T.CreateChecked(number) : T.CreateTruncating(number);
                    }
                }
                else if (unsigned)
                {
                    result = overflow ? T.CreateChecked(Unsigned(input)) : T.CreateTruncating(Unsigned(input));
                }
                else
                {
                    result = overflow ? T.CreateChecked(Bits(input)) : T.CreateTruncating(Bits(input));
                }

                stack.Push(wideNative ? Vm.NativeInteger(Bits(result), unsigned: false) : Normalize(result));
            }

            // LeanCLR's native Mono conversion narrows signed 64-bit intermediates for U4.
            // Its U8 conversion also retains the representable upper half of an unsigned word.
            private static long MonoUnsignedFloatBits(double value, bool wide)
            {
                const double signedLimit = 9223372036854775808d;
                if (value >= -signedLimit && value < signedLimit)
                {
                    return (long)value;
                }

                if (wide && value >= signedLimit && value < 2 * signedLimit)
                {
                    return unchecked((long)(ulong)value);
                }
                // x64's indefinite signed integer truncates to zero in a 32-bit result.
                return wide ? long.MinValue : 0;
            }
        }
    }
}
