using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;

namespace PlanetFreeze.Render
{
    /// <summary>
    /// A 64-bit fingerprint of a method body that does not depend on metadata token numbers: every instruction's
    /// opcode, every member / type / string operand by name, branch offsets, locals and exception clauses.
    /// Two builds of the game whose method has the same code give the same fingerprint; any change of the code
    /// (an added condition, a different field, another constant) gives a different one.
    /// Read from the assembly's metadata, so Harmony patches applied at run time do not change it.
    /// </summary>
    public static class IlFingerprint
    {
        private const ulong Offset = 14695981039346656037UL, Prime = 1099511628211UL;
        private static OpCode[] one, two;

        public static ulong Of(params MethodBase[] methods)
        {
            ulong h = Offset;
            foreach (MethodBase m in methods) Add(ref h, m);
            return h;
        }

        private static void Tables()
        {
            if (one != null) return;
            var a = new OpCode[256];
            var b = new OpCode[256];
            foreach (FieldInfo f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (f.FieldType != typeof(OpCode)) continue;
                var op = (OpCode)f.GetValue(null);
                ushort v = unchecked((ushort)op.Value);
                if (op.Size == 1) a[v] = op; else b[v & 0xFF] = op;
            }
            two = b;
            one = a;
        }

        private static void Add(ref ulong h, MethodBase m)
        {
            Tables();
            Add(ref h, MemberName(m));
            MethodBody body = m.GetMethodBody();
            if (body == null) { Add(ref h, "<no body>"); return; }
            Add(ref h, body.InitLocals ? 1 : 0);
            foreach (LocalVariableInfo l in body.LocalVariables)
            {
                Add(ref h, TypeName(l.LocalType));
                Add(ref h, l.IsPinned ? 1 : 0);
            }
            foreach (ExceptionHandlingClause c in body.ExceptionHandlingClauses)
            {
                Add(ref h, (int)c.Flags);
                Add(ref h, c.TryOffset); Add(ref h, c.TryLength); Add(ref h, c.HandlerOffset); Add(ref h, c.HandlerLength);
                if (c.Flags == ExceptionHandlingClauseOptions.Clause) Add(ref h, TypeName(c.CatchType));
                else if (c.Flags == ExceptionHandlingClauseOptions.Filter) Add(ref h, c.FilterOffset);
            }
            Module mod = m.Module;
            Type[] typeArgs = m.DeclaringType != null && m.DeclaringType.IsGenericType ? m.DeclaringType.GetGenericArguments() : null;
            Type[] methodArgs = m.IsGenericMethod ? m.GetGenericArguments() : null;
            byte[] il = body.GetILAsByteArray();
            int i = 0;
            while (i < il.Length)
            {
                OpCode op;
                byte code = il[i++];
                if (code == 0xFE) op = two[il[i++]]; else op = one[code];
                if (op.Name == null) throw new InvalidOperationException($"unknown opcode 0x{code:X2} at IL_{i - 1:X4} in {m.Name}");
                Add(ref h, op.Name);
                switch (op.OperandType)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar:
                        Add(ref h, il[i]); i += 1;
                        break;
                    case OperandType.InlineVar:
                        Add(ref h, il[i]); Add(ref h, il[i + 1]); i += 2;
                        break;
                    case OperandType.InlineBrTarget:
                    case OperandType.InlineI:
                    case OperandType.ShortInlineR:
                        Add(ref h, BitConverter.ToInt32(il, i)); i += 4;
                        break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        Add(ref h, BitConverter.ToInt32(il, i)); Add(ref h, BitConverter.ToInt32(il, i + 4)); i += 8;
                        break;
                    case OperandType.InlineString:
                        Add(ref h, "S:" + mod.ResolveString(BitConverter.ToInt32(il, i))); i += 4;
                        break;
                    case OperandType.InlineSig:
                        foreach (byte s in mod.ResolveSignature(BitConverter.ToInt32(il, i))) Add(ref h, s);
                        i += 4;
                        break;
                    case OperandType.InlineField:
                    case OperandType.InlineMethod:
                    case OperandType.InlineTok:
                    case OperandType.InlineType:
                        Add(ref h, MemberName(mod.ResolveMember(BitConverter.ToInt32(il, i), typeArgs, methodArgs))); i += 4;
                        break;
                    case OperandType.InlineSwitch:
                        int n = BitConverter.ToInt32(il, i); i += 4;
                        Add(ref h, n);
                        for (int k = 0; k < n; k++) { Add(ref h, BitConverter.ToInt32(il, i)); i += 4; }
                        break;
                    default:
                        throw new InvalidOperationException($"operand type {op.OperandType} not handled");
                }
            }
        }

        public static string MemberName(MemberInfo mi)
        {
            switch (mi)
            {
                case null: return "null";
                case Type t: return "T:" + TypeName(t);
                case FieldInfo f: return "F:" + TypeName(f.DeclaringType) + "::" + f.Name + ":" + TypeName(f.FieldType);
                case MethodBase mb:
                    var sb = new StringBuilder("M:").Append(TypeName(mb.DeclaringType)).Append("::").Append(mb.Name);
                    if (mb.IsGenericMethod)
                    {
                        sb.Append('<');
                        Type[] ga = mb.GetGenericArguments();
                        for (int k = 0; k < ga.Length; k++) { if (k > 0) sb.Append(','); sb.Append(TypeName(ga[k])); }
                        sb.Append('>');
                    }
                    sb.Append('(');
                    ParameterInfo[] ps = mb.GetParameters();
                    for (int k = 0; k < ps.Length; k++) { if (k > 0) sb.Append(','); sb.Append(TypeName(ps[k].ParameterType)); }
                    sb.Append(')');
                    if (mb is MethodInfo mInfo) sb.Append(':').Append(TypeName(mInfo.ReturnType));
                    return sb.ToString();
                default: return mi.MemberType + ":" + TypeName(mi.DeclaringType) + "::" + mi.Name;
            }
        }

        /// <summary>Type name without assembly versions (the same under Mono and the .NET Framework).</summary>
        public static string TypeName(Type t)
        {
            if (t == null) return "null";
            if (t.IsByRef) return TypeName(t.GetElementType()) + "&";
            if (t.IsPointer) return TypeName(t.GetElementType()) + "*";
            if (t.IsArray) return TypeName(t.GetElementType()) + "[" + new string(',', t.GetArrayRank() - 1) + "]";
            if (t.IsGenericParameter) return "!" + t.GenericParameterPosition;
            if (t.IsGenericType && !t.IsGenericTypeDefinition)
            {
                var sb = new StringBuilder(TypeName(t.GetGenericTypeDefinition())).Append('<');
                Type[] ga = t.GetGenericArguments();
                for (int k = 0; k < ga.Length; k++) { if (k > 0) sb.Append(','); sb.Append(TypeName(ga[k])); }
                return sb.Append('>').ToString();
            }
            if (t.IsNested) return TypeName(t.DeclaringType) + "+" + t.Name;
            return string.IsNullOrEmpty(t.Namespace) ? t.Name : t.Namespace + "." + t.Name;
        }

        private static void Add(ref ulong h, byte b) { h ^= b; h *= Prime; }

        private static void Add(ref ulong h, int v)
        {
            Add(ref h, (byte)v); Add(ref h, (byte)(v >> 8)); Add(ref h, (byte)(v >> 16)); Add(ref h, (byte)(v >> 24));
        }

        private static void Add(ref ulong h, string s)
        {
            foreach (char ch in s) { Add(ref h, (byte)ch); Add(ref h, (byte)(ch >> 8)); }
            Add(ref h, (byte)0xFF);
        }
    }
}

