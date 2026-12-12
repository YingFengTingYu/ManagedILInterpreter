using Mono.Cecil;
using Mono.Cecil.Cil;
using System.Runtime.CompilerServices;

namespace ManagedILInterpreter
{
    internal sealed partial record RuntimeProfile
    {
        internal bool ValidateOnDemand { get; init; }
    }

    internal partial class ManagedVm
    {
        private sealed class MethodValidation
        {
            internal bool Body;
            internal bool Reachable;
            internal bool Transfers;
            internal bool CheckedInt32;
            internal Int32Plan? Int32;
        }

        private readonly PortableResettableWeakTable<MethodDefinition, MethodValidation> validation = new();

        // Cecil 0.11 reads MethodImplAttributes.Async but does not name the flag.
        internal static bool IsRuntimeAsync(MethodDefinition method) =>
            (method.ImplAttributes & (MethodImplAttributes)0x2000) != 0;

        private void ValidateMethodBody(MethodDefinition method)
        {
            ManagedBcl.PrepareDynamicMethod(this, method);
            var state = validation.GetValue(method, static _ => new());
            if (state.Body)
            {
                return;
            }

            bool runtimeAsync = IsRuntimeAsync(method);
            if (runtimeAsync)
            {
                ValidateRuntimeAsyncDeclaration(method);
            }
            FixedArgumentCount(method);
            foreach (var instruction in method.Body.Instructions)
            {
                if (Profile.ValidateOnDemand && instruction.OpCode.Code == Code.Calli &&
                    (instruction.Operand is not Mono.Cecil.CallSite indirect || !ManagedSignature(indirect)))
                    throw At(method, instruction, $"unsupported IL operation '{instruction.OpCode}'");
                if (instruction.OpCode.Code == Code.Arglist && !IsVarArg(method))
                {
                    throw At(method, instruction, $"unsupported IL operation '{instruction.OpCode}'");
                }
                if (runtimeAsync && instruction.OpCode.Code == Code.Jmp)
                {
                    throw At(method, instruction, "jmp is unsupported in a runtime async method");
                }
                if (instruction.Operand is MethodReference site && ManagedBcl.IsRuntimeAsyncIntrinsic(site) &&
                    (!runtimeAsync || instruction.OpCode.Code != Code.Call))
                {
                    throw At(method, instruction, "runtime async await helpers require a direct call in a runtime async method");
                }
            }

            ValidateTransferLayout(method);
            state.Body = true;
        }

        private void ValidateRuntimeAsyncDeclaration(MethodDefinition method)
        {
            if (!method.HasBody || !method.IsIL || !method.IsManaged || method.IsPInvokeImpl || method.IsInternalCall || IsVarArg(method))
            {
                throw new VmFaultException($"Runtime async method '{method.FullName}' requires a managed CIL body and a non-vararg signature.");
            }
            if (!ManagedBcl.IsRuntimeAsyncReturn(method.ReturnType, out var resultType) ||
                resultType != null && ManagedBcl.InvalidGenericArgument(this, resultType))
            {
                throw new VmFaultException($"Runtime async method '{method.FullName}' must return Task, Task<T>, ValueTask or ValueTask<T>.");
            }
        }

        // Reject known-incompatible paths while the replacement is still staged. Actual
        // virtual targets and guest reflection are checked again when the VM dispatches.
        internal void CheckReachableMethods(List<MethodDefinition> roots) => CheckReachableMethods(roots, null);

        internal void CheckReachableMethods(List<MethodDefinition> roots, IlCompatibilityReport? report)
        {
            if (depth == 0)
            {
                started = System.Diagnostics.Stopwatch.GetTimestamp();
            }

            var pending = new Queue<MethodDefinition>(roots);
            var seen = new HashSet<MethodDefinition>();
            var initialized = new HashSet<TypeDefinition>();
            void CheckInitializers(TypeDefinition type)
            {
                if (!initialized.Add(type))
                {
                    return;
                }

                var module = type.Module.Types[0];
                if (type != module)
                {
                    CheckInitializers(module);
                }

                if (type.Methods.FirstOrDefault(m => m.IsStatic && m.IsConstructor) is { } initializer)
                {
                    pending.Enqueue(initializer);
                }
            }
            while (pending.TryDequeue(out var method))
            {
                if (!seen.Add(method))
                {
                    continue;
                }

                if (IsVirtualPythonTerminalProbe(method)) continue;
                CheckInitializers(method.DeclaringType);
                if (IsRuntimeAsync(method) && !method.HasBody)
                {
                    ValidateRuntimeAsyncDeclaration(method);
                }
                if (HostImport(method) != null) continue;
                if (IsDelegateStub(method) || method.IsAbstract)
                {
                    continue;
                }

                if (method.IsPInvokeImpl || method.IsInternalCall)
                {
                    ValidateNativeImport(method);
                    continue;
                }
                if (!method.HasBody)
                {
                    throw new VmFaultException($"Mod requires an unsupported native/runtime implementation of '{method.FullName}'.");
                }

                ValidateMethodBody(method);
                // Method bodies are checked by Call before execution. Framework capability
                // checks move to binding time, including calls from virtual targets.
                if (report == null && Profile.ValidateOnDemand) continue;
                var reachable = ReachablePlatformInstructions(method);
                foreach (var instruction in method.Body.Instructions)
                {
                    if (depth != 0)
                    {
                        Tick();
                    }

                    var code = instruction.OpCode.Code;
                    if (code == Code.No)
                    {
                        ValidateNoPrefix(method, instruction);
                    }

                    if (code == Code.Calli && (instruction.Operand is not Mono.Cecil.CallSite indirect || !ManagedSignature(indirect)))
                    {
                        throw At(method, instruction, $"unsupported IL operation '{instruction.OpCode}'");
                    }

                    if (reachable != null && !reachable.Contains(instruction)) continue;

                    if (instruction.Operand is FieldReference field && FindGuestType(field.DeclaringType) is { } fieldType &&
                                        code is Code.Ldsfld or Code.Ldsflda or Code.Stsfld)
                    {
                        CheckInitializers(fieldType);
                    }

                    if (instruction.Operand is not MethodReference called ||
                                        code is not (Code.Call or Code.Callvirt or Code.Jmp or Code.Newobj or Code.Ldftn or Code.Ldvirtftn))
                    {
                        continue;
                    }

                    var owner = ResolveType(called.DeclaringType, GenericContext.Empty);
                    var scope = PackageAssemblies.Scope(owner);
                    if (PackageAssemblies.IsFramework(scope) && (!assemblies.HasImage(scope, owner.Module) || PackageAssemblies.IsFSharp(scope)))
                    {
                        if (UnavailableCapability(owner, called))
                        {
                            var error = At(method, instruction, $"unavailable framework call '{called.FullName}'");
                            if (report == null) throw error;
                            report.AddIssue(roots[0].FullName, error.Message);
                        }
                        // A mapped FSharp.Core member may have a package-local implementation as well.
                        // The static binding wins, so checking that implementation would reject dead code.
                        continue;
                    }
                    if (assemblies.IsHostContract(scope))
                    {
                        continue;
                    }

                    var target = FindMethod(called, owner);
                    if (target is { } guest)
                    {
                        if (!IsObjectArrayDelegateFactory(guest.Method)) pending.Enqueue(guest.Method);
                    }
                    else if (code == Code.Jmp)
                    {
                        throw At(method, instruction, $"unresolved jmp destination '{called.FullName}'");
                    }
                    else if (IsVarArg(called) && FindGuestType(owner) != null)
                    {
                        throw At(method, instruction, $"unresolved variable-argument destination '{called.FullName}'");
                    }
                }
            }
            foreach (var method in seen)
            {
                if (assemblies.IsStreamModule(method.Module))
                {
                    validation.GetValue(method, static _ => new()).Reachable = true;
                }
            }
        }

        internal bool UnavailableCapability(TypeReference type, MethodReference site)
        {
            var ns = type.Namespace;
            var name = type.FullName;
            var method = site.Name;
            // Arithmetic on these scalar owners has no host capability. TryInvoke
            // still requires an exact supported member and framework identity.
            if (type == site.DeclaringType && ns == "System" && name is ("System.Int128" or "System.UInt128" or
                "System.Int64" or "System.UInt64" or "System.Math" or "System.MathF" or "System.BitConverter"))
                return false;
            if (ManagedBcl.IsChannelApi(site) || ManagedBcl.IsChannelEnumerationApi(site)) return false;
            if (ManagedBcl.IsTaskApi(site) || ManagedBcl.IsCancellationApi(site) || ManagedBcl.IsSemaphoreApi(site))
            {
                return false;
            }

            if (ns == "System.Net" && ManagedBcl.IsEndpointValueApi(site))
            {
                return false;
            }
            if (LoopbackTcp != null && (ManagedBcl.IsTcpListenerApi(site) || ManagedBcl.IsTcpStreamApi(site)))
            {
                return false;
            }
            if (IsArrayDataReferenceApi(site) || ManagedBcl.IsUnsafeUnbox(site)) return false;
            if (ManagedBcl.IsSocketExceptionApi(site) || ManagedBcl.IsUnreachableExceptionConstructor(site)) return false;
            if (ManagedBcl.IsErrorCategoryConstructor(site)) return false;
            if (ManagedBcl.IsBufferedStreamAsyncApi(site)) return false;

            if (ManagedBcl.IsInlineIntrinsic(site) || ManagedBcl.IsSpanCast(site) || ManagedBcl.IsSpanReference(site) ||
                ManagedBcl.IsListMarshal(site))
            {
                return false;
            }

            if (ManagedBcl.IsRuntimeCapabilityCall(site) || ManagedBcl.IsAttributeBuilderConstructor(site) || ManagedBcl.IsEmitCall(this, site) ||
                ManagedBcl.IsSupportedEmitMemberGetter(site) || ManagedBcl.IsEmitDynamicMethodMember(this, site) ||
                ManagedBcl.IsEmitAssemblyReflection(site))
            {
                return false;
            }

            if (ManagedBcl.IsWaitEventApi(site))
            {
                return false;
            }

            if (ManagedBcl.IsEmptyFileHandleApi(site))
            {
                return false;
            }

            if (name == ManagedBcl.FormatterType)
            {
                return !Profile.MonoCompatibility || !ManagedBcl.IsNrbfMethod(site);
            }

            if (ManagedBcl.AllowsEnvironment(this, site))
            {
                return false;
            }

            if (ns == "System.IO" && Profile.PackageFileSystem && ManagedBcl.IsPackageFileApi(site))
            {
                return false;
            }

            if (name == "System.GC" && method == "WaitForPendingFinalizers")
            {
                return !Profile.AllowExplicitCollection || site.HasThis || site.Parameters.Count != 0 || site.ReturnType.MetadataType != MetadataType.Void;
            }

            if (name == "System.GC" && method == "Collect")
            {
                return !Profile.AllowExplicitCollection || !ManagedBcl.IsCollect(site);
            }

            if (IsHeapApi(site) || IsHandleApi(site) || ManagedBcl.IsFileLoadExceptionApi(site) ||
                ManagedBcl.IsFileNotFoundExceptionGetter(site) || ManagedBcl.IsFileNotFoundExceptionConstructor(site) ||
                ManagedBcl.IsEndOfStreamExceptionConstructor(site) || ManagedBcl.IsLayoutAttributeGetter(site) || ManagedBcl.IsMarshalAsValueGetter(site))
            {
                return false;
            }

            if (ManagedBcl.IsDomainApi(site) || ManagedBcl.IsTypeDescriptorGetType(site) ||
                ManagedBcl.IsConsoleApi(Profile, site) || ns is "System.IO" or "System.IO.Compression" && ManagedBcl.IsMemoryIO(site))
            {
                return false;
            }

            if (ManagedBcl.IsDebuggerLog(site) || ManagedBcl.IsInterlocked(site) || ManagedBcl.IsProcessBitness(site) ||
                            ManagedBcl.IsMarshalLayout(site) || ManagedBcl.IsMarshalStructure(site) || ManagedBcl.IsModuleApi(site) || ManagedBcl.IsStackApi(site) ||
                            ManagedBcl.IsSingleThreadApi(site))
            {
                return false;
            }

            if (method == ".ctor" && site.FullName is ("System.Void System.IO.IOException::.ctor(System.String)" or
                "System.Void System.IO.InvalidDataException::.ctor(System.String)"))
            {
                return false;
            }
            if (ManagedBcl.IsAssemblyStreamApi(site))
            {
                return Profile.StreamImageCount == 0;
            }
            if (ManagedBcl.IsAssemblyFileLoad(site))
            {
                return !Profile.PackageFileSystem;
            }
            if (ManagedBcl.IsActivationApi(site))
            {
                return false;
            }

            if (name == "System.Environment" && method == "get_CurrentManagedThreadId" && !site.HasThis &&
                            site.Parameters.Count == 0 && site.ReturnType.MetadataType == MetadataType.Int32)
            {
                return false;
            }

            return ns is "System.IO" or "System.Net" or "System.Threading" or "System.Diagnostics"
                            || ns.StartsWith("System.IO.", StringComparison.Ordinal) || ns.StartsWith("System.Net.", StringComparison.Ordinal)
                            || ns.StartsWith("System.Threading.", StringComparison.Ordinal) || ns.StartsWith("System.Diagnostics.", StringComparison.Ordinal)
                            || ns is "System.Runtime.InteropServices" or "System.Runtime.Loader" or "System.Reflection.Emit"
                            || name is "System.Environment" or "System.Console" or "System.AppDomain" or "System.Activator"
                                or "System.Runtime.CompilerServices.Unsafe" or "System.Reflection.Assembly" or "System.Reflection.Module"
                            || (name == "System.Type" && method is "GetType" or "get_Assembly" or "get_Module");
        }

        internal static void ValidateNoPrefix(MethodDefinition method, Instruction prefix)
        {
            var target = prefix.Next;
            while (target?.OpCode.OpCodeType == OpCodeType.Prefix)
            {
                target = target.Next;
            }

            var mask = Convert.ToInt32(prefix.Operand);
            var allowed = target?.OpCode.Code switch
            {
                Code.Castclass or Code.Unbox => 1,
                Code.Ldelema or Code.Stelem_Ref or Code.Stelem_Any => 7,
                >= Code.Ldelem_I1 and <= Code.Stelem_Ref or Code.Ldelem_Any => 6,
                Code.Ldfld or Code.Stfld or Code.Callvirt or Code.Ldvirtftn => 4,
                _ => 0
            };
            if (allowed == 0 || (mask & ~allowed) != 0)
            {
                throw At(method, prefix, $"invalid no. mask 0x{mask:X2} for '{target?.OpCode.Name}'");
            }
        }

        private static VmFaultException At(MethodDefinition method, Instruction instruction, string detail) =>
            new($"{method.Module.Assembly.Name.Name}: {method.FullName} IL_{instruction.Offset:X4}: {detail}.");
    }
}
