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
                byte x => x,
                sbyte x => x,
                char x => x,
                short x => x,
                ushort x => x,
                bool x => x ? 1 : 0,
                _ => throw new VmFaultException("Expected an integer on the evaluation stack.")
            };

            private static ulong Unsigned(object? value, bool extendSignedNative = false) => value switch
            {
                int x => extendSignedNative ? unchecked((nuint)x) : unchecked((uint)x),
                nint x => unchecked((nuint)x),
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
                else if (left is int or long or nint && right is int or long or nint)
                {
                    // CoreCLR sign-extends int32 before cgt.un/clt.un against native int.
                    // The unsigned conditional branches zero-extend int32 instead.
                    bool extendSignedNative = code is (Code.Cgt_Un or Code.Clt_Un) && (left is nint || right is nint);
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
                                stack.Push(Binary(code, Bits(left), Bits(right)));
                            }
                            else if (left is nint || right is nint && code is not (Code.Shl or Code.Shr or Code.Shr_Un))
                            {
                                // Checked unsigned arithmetic widens int32 as unsigned in CoreCLR.
                                // LeanCLR's Mono interpreter widens as signed for these operations.
                                bool zeroExtend = !Vm.Profile.MonoCompatibility &&
                                    code is (Code.Add_Ovf_Un or Code.Sub_Ovf_Un or Code.Mul_Ovf_Un);
                                nint Promote(object? value) => zeroExtend ? unchecked((nint)Unsigned(value)) : (nint)Bits(value);
                                stack.Push(Binary(code, Promote(left), Promote(right)));
                            }
                            else
                            {
                                stack.Push(Binary(code, (int)Bits(left), (int)Bits(right)));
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
                                case nint n: stack.Push(code == Code.Neg ? -n : ~n); break;
                                default: throw Invalid($"Invalid {code} operand");
                            }
                            return;
                        }
                    case Code.Ckfinite:
                        {
                            var value = Pop();
                            double number = Float(value);
                            if (double.IsNaN(number) || double.IsInfinity(number))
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
                    case Code.Conv_I1: case Code.Conv_Ovf_I1: case Code.Conv_Ovf_I1_Un: ConvertInteger(code, 8, false); return;
                    case Code.Conv_U1: case Code.Conv_Ovf_U1: case Code.Conv_Ovf_U1_Un: ConvertInteger(code, 8, true); return;
                    case Code.Conv_I2: case Code.Conv_Ovf_I2: case Code.Conv_Ovf_I2_Un: ConvertInteger(code, 16, false); return;
                    case Code.Conv_U2: case Code.Conv_Ovf_U2: case Code.Conv_Ovf_U2_Un: ConvertInteger(code, 16, true); return;
                    case Code.Conv_I4: case Code.Conv_Ovf_I4: case Code.Conv_Ovf_I4_Un: ConvertInteger(code, 32, false); return;
                    case Code.Conv_U4: case Code.Conv_Ovf_U4: case Code.Conv_Ovf_U4_Un: ConvertInteger(code, 32, true); return;
                    case Code.Conv_I8: case Code.Conv_Ovf_I8: case Code.Conv_Ovf_I8_Un: ConvertInteger(code, 64, false); return;
                    case Code.Conv_U8: case Code.Conv_Ovf_U8: case Code.Conv_Ovf_U8_Un: ConvertInteger(code, 64, true); return;
                    case Code.Conv_I: case Code.Conv_Ovf_I: case Code.Conv_Ovf_I_Un: ConvertInteger(code, IntPtr.Size * 8, false, native: true); return;
                    case Code.Conv_U: case Code.Conv_Ovf_U: case Code.Conv_Ovf_U_Un: ConvertInteger(code, IntPtr.Size * 8, true, native: true); return;
                    default: throw Invalid($"Unsupported or unsafe IL opcode {code}");
                }
            }

            private static nint Binary(Code code, nint a, nint b) =>
                IntPtr.Size == 8 ? (nint)Binary(code, (long)a, (long)b) : Binary(code, (int)a, (int)b);

            private static int Binary(Code code, int a, int b)
            {
                unchecked
                {
                    uint ua = (uint)a, ub = (uint)b;
                    return code switch
                    {
                        Code.Add => a + b,
                        Code.Sub => a - b,
                        Code.Mul => a * b,
                        Code.Add_Ovf => checked(a + b),
                        Code.Sub_Ovf => checked(a - b),
                        Code.Mul_Ovf => checked(a * b),
                        Code.Add_Ovf_Un => (int)checked(ua + ub),
                        Code.Sub_Ovf_Un => (int)checked(ua - ub),
                        Code.Mul_Ovf_Un => (int)checked(ua * ub),
                        Code.Div => a / b,
                        Code.Rem => a % b,
                        Code.Div_Un => (int)(ua / ub),
                        Code.Rem_Un => (int)(ua % ub),
                        Code.And => a & b,
                        Code.Or => a | b,
                        Code.Xor => a ^ b,
                        Code.Shl => a << (int)b,
                        Code.Shr => a >> (int)b,
                        Code.Shr_Un => a >>> (int)b,
                        _ => throw new VmFaultException($"Invalid integer opcode '{code}'.")
                    };
                }
            }

            private static long Binary(Code code, long a, long b)
            {
                unchecked
                {
                    ulong ua = (ulong)a, ub = (ulong)b;
                    return code switch
                    {
                        Code.Add => a + b,
                        Code.Sub => a - b,
                        Code.Mul => a * b,
                        Code.Add_Ovf => checked(a + b),
                        Code.Sub_Ovf => checked(a - b),
                        Code.Mul_Ovf => checked(a * b),
                        Code.Add_Ovf_Un => (long)checked(ua + ub),
                        Code.Sub_Ovf_Un => (long)checked(ua - ub),
                        Code.Mul_Ovf_Un => (long)checked(ua * ub),
                        Code.Div => a / b,
                        Code.Rem => a % b,
                        Code.Div_Un => (long)(ua / ub),
                        Code.Rem_Un => (long)(ua % ub),
                        Code.And => a & b,
                        Code.Or => a | b,
                        Code.Xor => a ^ b,
                        Code.Shl => a << (int)b,
                        Code.Shr => a >> (int)b,
                        Code.Shr_Un => a >>> (int)b,
                        _ => throw new VmFaultException($"Invalid integer opcode '{code}'.")
                    };
                }
            }

            private void ConvertInteger(Code code, int width, bool targetUnsigned, bool native = false)
            {
                var input = Pop();
                if (input is string text && code is Code.Conv_I or Code.Conv_U)
                {
                    stack.Push(Vm.StringData(text).Add(-ManagedVm.StringDataOffset));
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
                bool overflow = code is not (Code.Conv_I1 or Code.Conv_U1 or Code.Conv_I2 or Code.Conv_U2
                    or Code.Conv_I4 or Code.Conv_U4 or Code.Conv_I8 or Code.Conv_U8 or Code.Conv_I or Code.Conv_U);
                bool unsigned = code is Code.Conv_U8 or Code.Conv_U or Code.Conv_Ovf_I1_Un or Code.Conv_Ovf_U1_Un
                    or Code.Conv_Ovf_I2_Un or Code.Conv_Ovf_U2_Un or Code.Conv_Ovf_I4_Un or Code.Conv_Ovf_U4_Un
                    or Code.Conv_Ovf_I8_Un or Code.Conv_Ovf_U8_Un or Code.Conv_Ovf_I_Un or Code.Conv_Ovf_U_Un;
                ulong result;
                if (input is float or double)
                {
                    double number = Float(input);
                    result = Vm.Profile.MonoCompatibility && code is Code.Conv_U4 or Code.Conv_U8 or Code.Conv_U
                        ? PortableIntegerConversion.FromSigned(MonoUnsignedFloatBits(number, width == 64), width, targetUnsigned, overflow: false)
                        : PortableIntegerConversion.FromFloat(number, width, targetUnsigned, overflow);
                }
                else
                {
                    result = unsigned
                        ? PortableIntegerConversion.FromUnsigned(Unsigned(input), width, targetUnsigned, overflow)
                        : PortableIntegerConversion.FromSigned(Bits(input), width, targetUnsigned, overflow);
                }

                unchecked
                {
                    if (native)
                        stack.Push((nint)(long)result);
                    else if (width == 64)
                        stack.Push((long)result);
                    else if (width == 32 || targetUnsigned)
                        stack.Push((int)result);
                    else
                        stack.Push(width == 8 ? (int)(sbyte)result : (int)(short)result);
                }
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
