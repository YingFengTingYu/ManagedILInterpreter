using System.Runtime.InteropServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal sealed partial record RuntimeProfile
    {
        internal bool SystemInformation { get; init; }
        internal bool UserAndMachineNames { get; init; }
        internal IReadOnlyDictionary<string, string>? Variables { get; init; }
        internal IReadOnlyDictionary<string, bool>? AppSwitches { get; init; }
        internal string[]? CommandLine { get; init; }
    }

    internal partial class ManagedVm
    {
        internal static StringComparer EnvironmentKeyComparer => PortableHostPlatform.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        internal int ExitCode { get; set; }
        internal string EntryFile { get; private set; } = "";
        private Dictionary<string, string>? variables;
        private Dictionary<string, bool>? appSwitches;

        internal bool ReadAppSwitch(string switchName, out bool value)
        {
            PortableHostGuards.ThrowIfNullOrEmpty(switchName);
            value = false;
            return (appSwitches ?? Profile.AppSwitches)?.TryGetValue(switchName, out value) == true;
        }

        internal void WriteAppSwitch(string switchName, bool value)
        {
            PortableHostGuards.ThrowIfNullOrEmpty(switchName);
            appSwitches ??= Profile.AppSwitches == null ? new(StringComparer.Ordinal) : PortableHostCollections.CopyDictionary(Profile.AppSwitches, StringComparer.Ordinal);
            appSwitches[switchName] = value;
        }
        internal static void ValidateEnvironmentKey(string key)
        {
            PortableHostGuards.ThrowIfNullOrEmpty(key);
            if (key.Contains('=') || key.Contains('\0'))
            {
                throw new ArgumentException("Invalid environment variable name.", nameof(key));
            }
        }

        internal string? GetVariable(string key)
        {
            PortableHostGuards.ThrowIfNull(key);
            var entries = variables ?? Profile.Variables;
            return entries != null && entries.TryGetValue(key, out var value) ? value : null;
        }

        internal void SetVariable(string key, string? value)
        {
            ValidateEnvironmentKey(key);
            variables ??= Profile.Variables == null ? new(EnvironmentKeyComparer) : PortableHostCollections.CopyDictionary(Profile.Variables, EnvironmentKeyComparer);
            if (value == null)
            {
                variables.Remove(key);
            }
            else
            {
                variables[key] = value;
            }
        }
    }

    internal static partial class ManagedBcl
    {
        private const string RuntimeInformationName = "System.Runtime.InteropServices.RuntimeInformation";
        private const string OSPlatformName = "System.Runtime.InteropServices.OSPlatform";

        internal static bool IsOSPlatformType(TypeReference type) => CapabilityType(type, OSPlatformName, RuntimeInformationName);

        private static bool IsPlatformSignature(MethodReference method) =>
            method.CallingConvention == MethodCallingConvention.Default && !method.ExplicitThis &&
            method is not MethodSpecification && !method.HasGenericParameters;

        private static bool IsOSPlatformApi(MethodReference method)
        {
            if (!IsPlatformSignature(method) || !IsOSPlatformType(method.DeclaringType))
            {
                return false;
            }

            return (method.HasThis, method.Name) switch
            {
                (false, "get_Windows" or "get_Linux" or "get_OSX" or "get_FreeBSD") =>
                    !method.HasParameters && IsOSPlatformType(method.ReturnType),
                (false, "Create") => IsOSPlatformType(method.ReturnType) && method.Parameters is [var name] &&
                    CapabilityType(name.ParameterType, "System.String"),
                (false, "op_Equality" or "op_Inequality") => CapabilityType(method.ReturnType, "System.Boolean") &&
                    method.Parameters is [var left, var right] && IsOSPlatformType(left.ParameterType) && IsOSPlatformType(right.ParameterType),
                (true, "Equals") => CapabilityType(method.ReturnType, "System.Boolean") && method.Parameters is [var other] &&
                    (IsOSPlatformType(other.ParameterType) || CapabilityType(other.ParameterType, "System.Object")),
                (true, "ToString") => !method.HasParameters && CapabilityType(method.ReturnType, "System.String"),
                (true, "GetHashCode") => !method.HasParameters && CapabilityType(method.ReturnType, "System.Int32"),
                _ => false
            };
        }

        internal static bool AllowsEnvironment(ManagedVm vm, MethodReference m)
        {
            if (IsOSPlatformApi(m))
            {
                return true;
            }

            if (m.HasThis)
            {
                return false;
            }

            if (m.DeclaringType.FullName == RuntimeInformationName)
            {
                return vm.Profile.SystemInformation && m.Name switch
                {
                    "get_ProcessArchitecture" or "get_OSArchitecture" => !m.HasParameters,
                    "IsOSPlatform" => IsPlatformSignature(m) && CapabilityType(m.DeclaringType, RuntimeInformationName, RuntimeInformationName) &&
                        CapabilityType(m.ReturnType, "System.Boolean") && m.Parameters is [var platform] && IsOSPlatformType(platform.ParameterType),
                    "get_FrameworkDescription" => IsPlatformSignature(m) && !m.HasParameters &&
                        CapabilityType(m.DeclaringType, RuntimeInformationName, RuntimeInformationName) && CapabilityType(m.ReturnType, "System.String"),
                    _ => false
                };
            }

            if (m.DeclaringType.FullName != "System.Environment")
            {
                return false;
            }

            return m.Name switch
            {
                "get_ExitCode" => m.Parameters.Count == 0,
                "set_ExitCode" => m.Parameters is [{ ParameterType.MetadataType: MetadataType.Int32 }],
                "get_TickCount" => vm.Profile.SystemInformation && ValidScalarSignature(m) && m.FullName == "System.Int32 System.Environment::get_TickCount()",
                "GetCommandLineArgs" => m.FullName == "System.String[] System.Environment::GetCommandLineArgs()",
                "GetEnvironmentVariable" => m.Parameters is [{ ParameterType.MetadataType: MetadataType.String }],
                "SetEnvironmentVariable" => m.Parameters is [{ ParameterType.MetadataType: MetadataType.String }, { ParameterType.MetadataType: MetadataType.String }],
                "get_OSVersion" or "get_ProcessorCount" or "get_SystemPageSize" or "get_Is64BitOperatingSystem" => vm.Profile.SystemInformation && m.Parameters.Count == 0,
                "get_UserName" or "get_MachineName" => vm.Profile.UserAndMachineNames && m.Parameters.Count == 0,
                _ => false
            };
        }

        private static bool TryEnvironment(ManagedVm vm, MethodReference m, object? target, object?[] args, out object? result)
        {
            result = null;
            if (m.DeclaringType.FullName == "System.AppContext" && !m.HasThis && ValidScalarSignature(m))
            {
                if (m.FullName == "System.Boolean System.AppContext::TryGetSwitch(System.String,System.Boolean&)" &&
                    args is [string or null, VmReference or null])
                {
                    result = vm.ReadAppSwitch((string)args[0]!, out bool value);
                    ((VmReference?)args[1] ?? throw new NullReferenceException()).Value = value;
                    return true;
                }
                if (m.FullName == "System.Void System.AppContext::SetSwitch(System.String,System.Boolean)" && args is [string or null, bool valueToSet])
                {
                    vm.WriteAppSwitch((string)args[0]!, valueToSet);
                    return true;
                }
            }
            if (target is OperatingSystem os && m.DeclaringType.FullName == "System.OperatingSystem" && args.Length == 0)
            {
                switch (m.Name)
                {
                    case "get_Platform": result = (int)os.Platform; return true;
                    case "get_VersionString" or "ToString": result = os.VersionString; return true;
                    case "get_Version": result = os.Version; return true;
                }
            }
            if (!AllowsEnvironment(vm, m))
            {
                return false;
            }

            if (IsOSPlatformType(m.DeclaringType))
            {
                result = CallOSPlatform(m, target is VmReference address ? address.Value : target, args);
                return true;
            }

            switch (m.Name)
            {
                case "GetCommandLineArgs":
                    string[] commandLine = vm.Profile.CommandLine is { } configured ? (string[])configured.Clone() : [vm.EntryFile];
                    result = vm.TrackScalarArray((ArrayType)m.ReturnType, commandLine);
                    break;
                case "get_ExitCode": result = vm.ExitCode; break;
                case "get_TickCount": result = Environment.TickCount; break;
                case "set_ExitCode": vm.ExitCode = (int)args[0]!; break;
                case "GetEnvironmentVariable": result = vm.GetVariable((string)args[0]!); break;
                case "SetEnvironmentVariable": vm.SetVariable((string)args[0]!, (string?)args[1]); break;
                case "get_OSVersion": result = Environment.OSVersion; break;
                case "get_ProcessorCount": result = Environment.ProcessorCount; break;
                case "get_SystemPageSize": result = Environment.SystemPageSize; break;
                case "get_Is64BitOperatingSystem": result = Environment.Is64BitOperatingSystem; break;
                case "get_UserName": result = Environment.UserName; break;
                case "get_MachineName": result = Environment.MachineName; break;
                case "get_ProcessArchitecture": result = (int)RuntimeInformation.ProcessArchitecture; break;
                case "get_OSArchitecture": result = (int)RuntimeInformation.OSArchitecture; break;
                case "get_FrameworkDescription": result = RuntimeInformation.FrameworkDescription; break;
                case "IsOSPlatform": result = RuntimeInformation.IsOSPlatform((OSPlatform)args[0]!); break;
                default: return false;
            }
            return true;
        }

        private static object CallOSPlatform(MethodReference method, object? target, object?[] args) => method.Name switch
        {
            "get_Windows" => OSPlatform.Windows,
            "get_Linux" => OSPlatform.Linux,
            "get_OSX" => OSPlatform.OSX,
            "get_FreeBSD" => PortableHostPlatform.FreeBSD,
            "Create" => OSPlatform.Create((string)args[0]!),
            "op_Equality" => (OSPlatform)args[0]! == (OSPlatform)args[1]!,
            "op_Inequality" => (OSPlatform)args[0]! != (OSPlatform)args[1]!,
            "Equals" => ((OSPlatform)target!).Equals(args[0]),
            "ToString" => ((OSPlatform)target!).ToString(),
            "GetHashCode" => ((OSPlatform)target!).GetHashCode(),
            _ => throw new VmFaultException($"Unbound platform value member '{method.FullName}'.")
        };
    }
}
