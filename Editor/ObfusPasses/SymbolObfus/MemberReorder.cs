// Copyright 2025 Code Philosophy
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using dnlib.DotNet;
using Obfuz.Utils;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Obfuz.ObfusPasses.SymbolObfus
{
    public class MemberReorder
    {
        private readonly Random _random;
        private readonly IObfuscationPolicy _renamePolicy;
        private readonly bool _fieldChurn;
        private readonly int _fieldJunkMin;
        private readonly int _fieldJunkMax;
        private readonly HashSet<TypeDef> _serializedLayoutBases = new HashSet<TypeDef>();

        private static readonly string[] JunkPalette = { "i4", "i8", "r4", "r8", "bo", "u1", "i2", "u4", "u8", "st", "ob" };

        public MemberReorder(int seed, IObfuscationPolicy renamePolicy)
            : this(seed, renamePolicy, false, 0, 0)
        {
        }

        public MemberReorder(int seed, IObfuscationPolicy renamePolicy, bool fieldChurn, int fieldJunkMin, int fieldJunkMax)
        {
            if (seed == 0)
            {
                throw new Exception("SymbolObfuscationSettings.enableMemberReordering requires a non-zero nameRandomSeed, otherwise the member layout is identical in every build.");
            }
            if (fieldChurn && (fieldJunkMin < 0 || fieldJunkMax < fieldJunkMin))
            {
                throw new Exception($"SymbolObfuscationSettings.fieldChurn requires 0 <= fieldJunkMin <= fieldJunkMax, got fieldJunkMin={fieldJunkMin}, fieldJunkMax={fieldJunkMax}.");
            }
            _random = new Random(seed);
            _renamePolicy = renamePolicy;
            _fieldChurn = fieldChurn;
            _fieldJunkMin = fieldJunkMin;
            _fieldJunkMax = fieldJunkMax;
        }

        public void Process(List<ModuleDef> modules)
        {
            foreach (ModuleDef mod in modules)
            {
                foreach (TypeDef type in mod.GetTypes())
                {
                    if (type.IsSerializable)
                    {
                        PinBaseLayout(type);
                    }
                }
            }
            foreach (ModuleDef mod in modules)
            {
                Reorder(mod.Types, t => t.IsGlobalModuleType || IsPositionPinnedType(t));
                foreach (TypeDef type in mod.GetTypes().ToList())
                {
                    if (_fieldChurn && IsFieldChurnTarget(type))
                    {
                        Reorder(type.Fields, IsLockedField);
                        InsertJunkFields(type);
                    }
                    else if (MayReorderFields(type))
                    {
                        Reorder(type.Fields, f => !_renamePolicy.NeedRename(f));
                    }
                    Reorder(type.Methods, IsPositionPinnedMethod);
                    Reorder(type.Properties, p => !_renamePolicy.NeedRename(p));
                    Reorder(type.Events, e => !_renamePolicy.NeedRename(e));
                }
                mod.ResetTypeDefFindCache();
            }
        }

        private void PinBaseLayout(TypeDef type)
        {
            for (ITypeDefOrRef baseType = type.BaseType; baseType != null; )
            {
                TypeDef baseTypeDef = baseType.ResolveTypeDef()
                    ?? (baseType as TypeSpec)?.TypeSig.ToGenericInstSig()?.GenericType?.TypeDefOrRef?.ResolveTypeDef();
                if (baseTypeDef == null || !_serializedLayoutBases.Add(baseTypeDef))
                {
                    return;
                }
                baseType = baseTypeDef.BaseType;
            }
        }

        private bool IsPositionPinnedType(TypeDef type)
        {
            if (!_renamePolicy.NeedRename(type))
            {
                return true;
            }
            return HasRuntimeInitializeOnLoadMethod(type);
        }

        private static bool HasRuntimeInitializeOnLoadMethod(TypeDef type)
        {
            return type.Methods.Any(MetaUtil.HasRuntimeInitializeOnLoadMethodAttribute)
                || type.NestedTypes.Any(HasRuntimeInitializeOnLoadMethod);
        }

        private bool IsPositionPinnedMethod(MethodDef method)
        {
            if (method.IsVirtual || method.IsAbstract || method.HasOverrides)
            {
                return true;
            }
            if (MetaUtil.HasRuntimeInitializeOnLoadMethodAttribute(method))
            {
                return true;
            }
            return !_renamePolicy.NeedRename(method);
        }

        private bool MayReorderFields(TypeDef type)
        {
            if (!_renamePolicy.NeedRename(type) || _serializedLayoutBases.Contains(type))
            {
                return false;
            }
            if (type.IsEnum || type.IsValueType)
            {
                return false;
            }
            if (type.IsSequentialLayout || type.IsExplicitLayout)
            {
                return false;
            }
            if (MetaUtil.IsScriptOrSerializableType(type))
            {
                return false;
            }
            return !type.Fields.Any(f => f.FieldOffset != null);
        }

        private bool IsHardLayoutPinned(TypeDef type)
        {
            if (type.IsEnum || type.IsValueType)
            {
                return true;
            }
            if (type.IsSequentialLayout || type.IsExplicitLayout)
            {
                return true;
            }
            return type.Fields.Any(f => f.FieldOffset != null);
        }

        private bool IsFieldChurnTarget(TypeDef type)
        {
            if (type.IsGlobalModuleType || type.IsInterface)
            {
                return false;
            }
            if (IsHardLayoutPinned(type))
            {
                return false;
            }
            if (_serializedLayoutBases.Contains(type))
            {
                return true;
            }
            return MetaUtil.IsScriptOrSerializableType(type);
        }

        private static bool IsLockedField(FieldDef field)
        {
            if (field.IsStatic || field.IsLiteral || field.IsNotSerialized || field.IsInitOnly)
            {
                return false;
            }
            if (field.IsPublic)
            {
                return true;
            }
            return field.CustomAttributes.Any(c => c.TypeFullName == "UnityEngine.SerializeField"
                || c.TypeFullName == "UnityEngine.SerializeReference");
        }

        private void InsertJunkFields(TypeDef type)
        {
            int count = _random.Next(_fieldJunkMin, _fieldJunkMax + 1);
            if (count <= 0)
            {
                return;
            }
            List<TypeSig> palette = BuildJunkPalette(type.Module);
            var used = new HashSet<string>(type.Fields.Select(f => f.Name.String));
            for (int i = 0; i < count; i++)
            {
                string name;
                do
                {
                    name = JunkPalette[_random.Next(JunkPalette.Length)] + "_" + _random.Next(int.MaxValue).ToString("x");
                }
                while (!used.Add(name));
                TypeSig sig = palette[_random.Next(palette.Count)];
                var field = new FieldDefUser(name, new FieldSig(sig), FieldAttributes.Private | FieldAttributes.NotSerialized);
                int pos = _random.Next(type.Fields.Count + 1);
                type.Fields.Insert(pos, field);
            }
        }

        private static List<TypeSig> BuildJunkPalette(ModuleDef module)
        {
            ICorLibTypes corLib = module.CorLibTypes;
            var palette = new List<TypeSig>
            {
                corLib.Int32,
                corLib.Int64,
                corLib.Single,
                corLib.Double,
                corLib.Boolean,
                corLib.Byte,
                corLib.Int16,
                corLib.UInt32,
                corLib.UInt64,
                corLib.String,
                corLib.Object,
            };
            AssemblyRef coreModule = module.GetAssemblyRefs().FirstOrDefault(a => a.Name == "UnityEngine.CoreModule");
            if (coreModule != null)
            {
                palette.Add(new ValueTypeSig(new TypeRefUser(module, "UnityEngine", "Vector2", coreModule)));
                palette.Add(new ValueTypeSig(new TypeRefUser(module, "UnityEngine", "Vector3", coreModule)));
            }
            return palette;
        }

        private void Reorder<T>(IList<T> members, Func<T, bool> isPinned)
        {
            int count = members.Count;
            if (count < 2)
            {
                return;
            }

            var order = new List<T>(count);
            var movableSlots = new List<int>();
            for (int i = 0; i < count; i++)
            {
                T member = members[i];
                order.Add(member);
                if (!isPinned(member))
                {
                    movableSlots.Add(i);
                }
            }
            if (movableSlots.Count < 2)
            {
                return;
            }

            var movable = movableSlots.Select(i => order[i]).ToList();
            for (int i = movable.Count - 1; i > 0; i--)
            {
                int j = _random.Next(i + 1);
                T tmp = movable[i];
                movable[i] = movable[j];
                movable[j] = tmp;
            }
            for (int i = 0; i < movableSlots.Count; i++)
            {
                order[movableSlots[i]] = movable[i];
            }

            members.Clear();
            foreach (T member in order)
            {
                members.Add(member);
            }
        }
    }
}
