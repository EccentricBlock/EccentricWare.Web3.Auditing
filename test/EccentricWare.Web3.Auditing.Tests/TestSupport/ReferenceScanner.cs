using System.Reflection;
using System.Reflection.Emit;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// Finds every place a type refers to a type from a set of assemblies: its base type, interfaces, generic constraints, attributes,
/// fields, properties, events and the signatures of its methods, plus, inside method bodies, the local variables, the catch types and
/// every type, method and field token the IL uses (calls, <c>newobj</c>, <c>castclass</c>, <c>ldtoken</c>, field access). It exists to
/// prove that a set of types does not depend on EF Core, so the EF code can move to its own package, and to prove that the EF code
/// does not call something forbidden.
/// </summary>
/// <remarks>
/// Limits: it reads the metadata and the IL of the types it is given, one level, and it does not follow a call into another method to
/// see what that method uses (that method is a type of its own and is scanned as one). A reference that exists only inside a
/// generic instantiation the IL builds at run time, or through reflection by name, is not seen.
/// </remarks>
internal static class ReferenceScanner
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.FieldType == typeof(OpCode))
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    /// <summary>Every reference from <paramref name="type"/> to a type whose assembly name starts with one of <paramref name="assemblyPrefixes"/>.</summary>
    public static List<string> References(Type type, params string[] assemblyPrefixes)
    {
        List<string> found = [];
        bool Matches(Type? t) => IsFrom(t, assemblyPrefixes, []);
        void Check(string where, Type? t)
        {
            if (Matches(t))
            {
                found.Add($"{type.FullName}: {where} refers to {t}");
            }
        }

        Check("base type", type.BaseType);
        foreach (Type i in type.GetInterfaces())
        {
            Check("interface", i);
        }

        foreach (Type parameter in type.IsGenericTypeDefinition ? type.GetGenericArguments() : [])
        {
            foreach (Type constraint in parameter.GetGenericParameterConstraints())
            {
                Check("generic constraint", constraint);
            }
        }

        foreach (CustomAttributeData attribute in type.CustomAttributes)
        {
            CheckAttribute(attribute, $"attribute on {type.Name}", Check);
        }

        foreach (FieldInfo field in type.GetFields(Declared))
        {
            Check($"field {field.Name}", field.FieldType);
            foreach (CustomAttributeData attribute in field.CustomAttributes)
            {
                CheckAttribute(attribute, $"attribute on field {field.Name}", Check);
            }
        }

        foreach (PropertyInfo property in type.GetProperties(Declared))
        {
            Check($"property {property.Name}", property.PropertyType);
            foreach (CustomAttributeData attribute in property.CustomAttributes)
            {
                CheckAttribute(attribute, $"attribute on property {property.Name}", Check);
            }
        }

        foreach (EventInfo member in type.GetEvents(Declared))
        {
            Check($"event {member.Name}", member.EventHandlerType);
        }

        foreach (MethodBase method in type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
        {
            if (method is MethodInfo info)
            {
                Check($"return type of {method.Name}", info.ReturnType);
                foreach (CustomAttributeData attribute in info.ReturnParameter.CustomAttributes)
                {
                    CheckAttribute(attribute, $"return attribute of {method.Name}", Check);
                }
            }

            foreach (ParameterInfo parameter in method.GetParameters())
            {
                Check($"parameter {parameter.Name} of {method.Name}", parameter.ParameterType);
            }

            foreach (CustomAttributeData attribute in method.CustomAttributes)
            {
                CheckAttribute(attribute, $"attribute on {method.Name}", Check);
            }

            ScanBody(type, method, Check);
        }

        foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            found.AddRange(References(nested, assemblyPrefixes));
        }

        return found;
    }

    /// <summary>Every member (method, constructor, field) that the IL of <paramref name="type"/> uses, as a resolved <see cref="MemberInfo"/>.</summary>
    public static List<MemberInfo> UsedMembers(Type type)
    {
        List<MemberInfo> members = [];
        foreach (MethodBase method in type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
        {
            members.AddRange(TokensOf(type, method));
        }

        foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            members.AddRange(UsedMembers(nested));
        }

        return members;
    }

    private static void CheckAttribute(CustomAttributeData attribute, string where, Action<string, Type?> check)
    {
        check(where, attribute.AttributeType);
        foreach (CustomAttributeTypedArgument argument in attribute.ConstructorArguments)
        {
            if (argument.Value is Type referenced)
            {
                check(where + " argument", referenced);
            }
        }
    }

    private static void ScanBody(Type owner, MethodBase method, Action<string, Type?> check)
    {
        MethodBody? body = method.GetMethodBody();
        if (body is null)
        {
            return;
        }

        foreach (LocalVariableInfo local in body.LocalVariables)
        {
            check($"a local variable in {method.Name}", local.LocalType);
        }

        foreach (ExceptionHandlingClause clause in body.ExceptionHandlingClauses)
        {
            if (clause.Flags == ExceptionHandlingClauseOptions.Clause)
            {
                check($"a catch clause in {method.Name}", clause.CatchType);
            }
        }

        foreach (MemberInfo member in TokensOf(owner, method))
        {
            check($"the IL of {method.Name} uses {member.DeclaringType?.Name}.{member.Name}, whose declaring type", member.DeclaringType);
            switch (member)
            {
                case MethodInfo info:
                    check($"the IL of {method.Name} calls {member.Name}, whose return type", info.ReturnType);
                    foreach (ParameterInfo parameter in info.GetParameters())
                    {
                        check($"the IL of {method.Name} calls {member.Name}, whose parameter", parameter.ParameterType);
                    }

                    break;
                case FieldInfo field:
                    check($"the IL of {method.Name} uses the field {member.Name}, whose type", field.FieldType);
                    break;
                case Type type:
                    check($"the IL of {method.Name} uses the type", type);
                    break;
            }
        }
    }

    // Reads the method's IL and resolves every metadata token an instruction carries.
    private static IEnumerable<MemberInfo> TokensOf(Type owner, MethodBase method)
    {
        byte[]? il = method.GetMethodBody()?.GetILAsByteArray();
        if (il is null)
        {
            yield break;
        }

        Type[]? typeArguments = owner.IsGenericType ? owner.GetGenericArguments() : null;
        Type[]? methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        int position = 0;
        while (position < il.Length)
        {
            OpCode code = il[position] == 0xFE ? OpCodesByValue[(short)(0xFE00 | il[position + 1])] : OpCodesByValue[il[position]];
            position += code.Size;
            int operandSize = code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (BitConverter.ToInt32(il, position) * 4),
                _ => 4,
            };

            if (code.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok)
            {
                MemberInfo? resolved = null;
                try
                {
                    resolved = method.Module.ResolveMember(BitConverter.ToInt32(il, position), typeArguments, methodArguments);
                }
                catch (ArgumentException)
                {
                    // a token that is not a member (for example a signature): nothing to resolve
                }

                if (resolved is not null)
                {
                    yield return resolved;
                }
            }

            position += operandSize;
        }
    }

    private static bool IsFrom(Type? type, string[] assemblyPrefixes, HashSet<Type> visiting)
    {
        if (type is null || !visiting.Add(type))
        {
            return false;
        }

        if (type.HasElementType)
        {
            return IsFrom(type.GetElementType(), assemblyPrefixes, visiting);
        }

        if (type.IsGenericParameter)
        {
            return type.GetGenericParameterConstraints().Any(c => IsFrom(c, assemblyPrefixes, visiting));
        }

        string? assembly = type.Assembly.GetName().Name;
        if (assembly is not null && assemblyPrefixes.Any(p => assembly.StartsWith(p, StringComparison.Ordinal)))
        {
            return true;
        }

        return type.IsGenericType && type.GetGenericArguments().Any(a => IsFrom(a, assemblyPrefixes, visiting));
    }
}
