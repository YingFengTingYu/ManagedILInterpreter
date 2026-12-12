#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_HOST
using System;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace ManagedILInterpreter;

internal static class PortableHostReflection
{
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    internal static FieldInfo Field(Type type, string name) =>
        type.GetField(name, Instance) ?? throw new MissingFieldException(type.FullName, name);

    internal static MethodInfo Method(Type type, string name, params Type[] parameters) =>
        type.GetMethod(name, Instance, null, parameters, null) ?? throw new MissingMethodException(type.FullName, name);

    internal static object? Invoke(MethodInfo method, object target, params object?[] arguments)
    {
        try { return method.Invoke(target, arguments); }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}
#endif
