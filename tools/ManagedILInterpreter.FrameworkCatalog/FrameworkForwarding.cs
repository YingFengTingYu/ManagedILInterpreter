using Mono.Cecil;
using Mono.Cecil.Cil;

// Recognize a default interface method that passes its arguments unchanged to a
// constrained static interface slot. Store the call descriptor without its IL.
sealed class FrameworkForwarding
{
    private readonly List<(MethodDefinition Source, GenericParameter Constraint, MethodDefinition Target,
        TypeReference[] TypeArguments, TypeReference[] MethodArguments)> calls = [];

    public void Record(MethodDefinition source, MethodDefinition replacement)
    {
        if (!source.DeclaringType.IsInterface || !source.IsStatic || !source.IsVirtual || !source.HasBody || source.RVA == 0)
        {
            return;
        }

        var body = source.Body;
        var instructions = body.Instructions;
        if (body.HasVariables || body.HasExceptionHandlers || instructions.Count != source.Parameters.Count + 3 ||
            instructions[^3].OpCode.Code != Code.Constrained || instructions[^3].Operand is not GenericParameter constraint ||
            instructions[^2].OpCode.Code != Code.Call || instructions[^2].Operand is not MethodReference call ||
            instructions[^1].OpCode.Code != Code.Ret)
        {
            return;
        }

        for (int i = 0; i < source.Parameters.Count; i++)
        {
            if (ArgumentIndex(instructions[i]) != i)
            {
                return;
            }
        }

        var target = call.Resolve();
        if (target is not { IsStatic: true, IsVirtual: true, DeclaringType.IsInterface: true } ||
            target.Parameters.Count != source.Parameters.Count)
        {
            return;
        }

        TypeReference[] typeArguments = call.DeclaringType is GenericInstanceType type ? type.GenericArguments.ToArray() : [];
        TypeReference[] methodArguments = call is GenericInstanceMethod method ? method.GenericArguments.ToArray() : [];
        if (typeArguments.Length != target.DeclaringType.GenericParameters.Count || methodArguments.Length != target.GenericParameters.Count ||
            typeArguments.Concat(methodArguments).Any(argument => argument is TypeSpecification) ||
            Signature(source.ReturnType, [], []) != Signature(target.ReturnType, typeArguments, methodArguments))
        {
            return;
        }

        for (int i = 0; i < source.Parameters.Count; i++)
        {
            if (Signature(source.Parameters[i].ParameterType, [], []) != Signature(target.Parameters[i].ParameterType, typeArguments, methodArguments))
            {
                return;
            }
        }

        calls.Add((replacement, constraint, target, typeArguments, methodArguments));
    }

    private static int ArgumentIndex(Instruction instruction) => instruction.OpCode.Code switch
    {
        Code.Ldarg_0 => 0,
        Code.Ldarg_1 => 1,
        Code.Ldarg_2 => 2,
        Code.Ldarg_3 => 3,
        Code.Ldarg or Code.Ldarg_S when instruction.Operand is ParameterDefinition parameter => parameter.Index,
        _ => -1
    };

    private static string AssemblyName(TypeReference type) => type.Scope switch
    {
        AssemblyNameReference assembly => assembly.Name,
        ModuleDefinition module => module.Assembly.Name.Name,
        _ => throw new InvalidOperationException($"Unknown assembly for {type.FullName}.")
    };

    private static string Signature(TypeReference type, TypeReference[] types, TypeReference[] methods)
    {
        string Project(TypeReference element) => Signature(element, types, methods);
        return type switch
        {
            GenericParameter parameter => ParameterSignature(parameter, types, methods),
            GenericInstanceType generic => Project(generic.ElementType) + "<" + string.Join(",", generic.GenericArguments.Select(Project)) + ">",
            ByReferenceType reference => Project(reference.ElementType) + "&",
            PointerType pointer => Project(pointer.ElementType) + "*",
            ArrayType array => Project(array.ElementType) + "[" + string.Join(",", array.Dimensions) + "]",
            RequiredModifierType modifier => Project(modifier.ElementType) + " modreq(" + Project(modifier.ModifierType) + ")",
            OptionalModifierType modifier => Project(modifier.ElementType) + " modopt(" + Project(modifier.ModifierType) + ")",
            _ => AssemblyName(type) + ":" + type.FullName
        };
    }

    private static string ParameterSignature(GenericParameter parameter, TypeReference[] types, TypeReference[] methods)
    {
        bool isMethod = parameter.Type == GenericParameterType.Method;
        var arguments = isMethod ? methods : types;
        return parameter.Position < arguments.Length ? Signature(arguments[parameter.Position], [], []) :
            (isMethod ? "!!" : "!") + parameter.Position;
    }

    public void Write(BinaryWriter writer)
    {
        writer.Write(calls.Count);
        foreach (var (source, constraint, target, types, methods) in calls)
        {
            writer.Write(source.MetadataToken.ToInt32());
            WriteArgument(writer, constraint);
            writer.Write(target.Module.Assembly.Name.Name);
            writer.Write(target.DeclaringType.FullName);
            writer.Write(target.MetadataToken.ToInt32());
            WriteArguments(writer, types);
            WriteArguments(writer, methods);
        }
    }

    private static void WriteArguments(BinaryWriter writer, TypeReference[] types)
    {
        writer.Write(types.Length);
        foreach (var type in types)
        {
            WriteArgument(writer, type);
        }
    }

    private static void WriteArgument(BinaryWriter writer, TypeReference type)
    {
        if (type is GenericParameter parameter)
        {
            writer.Write(parameter.Type == GenericParameterType.Method ? (byte)1 : (byte)0);
            writer.Write(parameter.Position);
        }
        else
        {
            writer.Write((byte)2);
            writer.Write(AssemblyName(type));
            writer.Write(type.FullName);
        }
    }
}
