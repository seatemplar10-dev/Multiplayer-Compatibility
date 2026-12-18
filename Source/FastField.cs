using System;
using System.Reflection;
using System.Reflection.Emit;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Compiled DynamicMethod field/method accessors for hot-path MP compat hooks.
    /// Eliminates FieldInfo.GetValue/SetValue reflection overhead, boxing, and
    /// FieldAccessor.VerifyInstanceField casts on high-frequency faction swaps and ticks.
    /// </summary>
    internal static class FastField
    {
        internal static Func<object, TVal> MakeGetter<TVal>(FieldInfo field)
        {
            if (field == null || field.IsStatic || field.DeclaringType == null || field.DeclaringType.IsValueType)
                return null;
            if (!ValidateReadType(field.FieldType, typeof(TVal)))
                return null;

            try
            {
                var dm = new DynamicMethod(
                    $"FastGet_{field.DeclaringType.Name}_{field.Name}",
                    typeof(TVal),
                    new[] { typeof(object) },
                    field.DeclaringType,
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, field.DeclaringType);
                il.Emit(OpCodes.Ldfld, field);
                EmitConvertOut(il, field.FieldType, typeof(TVal));
                il.Emit(OpCodes.Ret);
                return (Func<object, TVal>)dm.CreateDelegate(typeof(Func<object, TVal>));
            }
            catch
            {
                return null;
            }
        }

        internal static Action<object, TVal> MakeSetter<TVal>(FieldInfo field)
        {
            if (field == null || field.IsStatic || field.IsInitOnly || field.DeclaringType == null || field.DeclaringType.IsValueType)
                return null;
            if (!ValidateWriteType(typeof(TVal), field.FieldType))
                return null;

            try
            {
                var dm = new DynamicMethod(
                    $"FastSet_{field.DeclaringType.Name}_{field.Name}",
                    typeof(void),
                    new[] { typeof(object), typeof(TVal) },
                    field.DeclaringType,
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, field.DeclaringType);
                il.Emit(OpCodes.Ldarg_1);
                EmitConvertIn(il, typeof(TVal), field.FieldType);
                il.Emit(OpCodes.Stfld, field);
                il.Emit(OpCodes.Ret);
                return (Action<object, TVal>)dm.CreateDelegate(typeof(Action<object, TVal>));
            }
            catch
            {
                return null;
            }
        }

        internal static Func<TVal> MakeStaticGetter<TVal>(FieldInfo field)
        {
            if (field == null || !field.IsStatic || field.IsLiteral || field.DeclaringType == null)
                return null;
            if (!ValidateReadType(field.FieldType, typeof(TVal)))
                return null;

            try
            {
                var dm = new DynamicMethod(
                    $"FastStaticGet_{field.DeclaringType.Name}_{field.Name}",
                    typeof(TVal),
                    Type.EmptyTypes,
                    field.DeclaringType,
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldsfld, field);
                EmitConvertOut(il, field.FieldType, typeof(TVal));
                il.Emit(OpCodes.Ret);
                return (Func<TVal>)dm.CreateDelegate(typeof(Func<TVal>));
            }
            catch
            {
                return null;
            }
        }

        internal static Action<TVal> MakeStaticSetter<TVal>(FieldInfo field)
        {
            if (field == null || !field.IsStatic || field.IsInitOnly || field.IsLiteral || field.DeclaringType == null)
                return null;
            if (!ValidateWriteType(typeof(TVal), field.FieldType))
                return null;

            try
            {
                var dm = new DynamicMethod(
                    $"FastStaticSet_{field.DeclaringType.Name}_{field.Name}",
                    typeof(void),
                    new[] { typeof(TVal) },
                    field.DeclaringType,
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                EmitConvertIn(il, typeof(TVal), field.FieldType);
                il.Emit(OpCodes.Stsfld, field);
                il.Emit(OpCodes.Ret);
                return (Action<TVal>)dm.CreateDelegate(typeof(Action<TVal>));
            }
            catch
            {
                return null;
            }
        }

        internal static Action<object> MakeInstanceVoid0(MethodInfo method)
        {
            if (method == null || method.IsStatic || method.ContainsGenericParameters || method.DeclaringType == null || method.DeclaringType.IsValueType
                || method.ReturnType != typeof(void) || method.GetParameters().Length != 0)
                return null;

            try
            {
                var dm = new DynamicMethod(
                    $"FastCall0_{method.DeclaringType.Name}_{method.Name}",
                    typeof(void),
                    new[] { typeof(object) },
                    method.DeclaringType,
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, method.DeclaringType);
                il.Emit(method.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, method);
                il.Emit(OpCodes.Ret);
                return (Action<object>)dm.CreateDelegate(typeof(Action<object>));
            }
            catch
            {
                return null;
            }
        }

        internal static Func<object, TResult> MakeInstanceFunc0<TResult>(MethodInfo method)
        {
            if (method == null || method.IsStatic || method.ContainsGenericParameters || method.DeclaringType == null || method.DeclaringType.IsValueType
                || method.ReturnType == typeof(void) || method.GetParameters().Length != 0 || !ValidateReadType(method.ReturnType, typeof(TResult)))
                return null;

            try
            {
                var dm = new DynamicMethod(
                    $"FastFunc0_{method.DeclaringType.Name}_{method.Name}",
                    typeof(TResult),
                    new[] { typeof(object) },
                    method.DeclaringType,
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, method.DeclaringType);
                il.Emit(method.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, method);
                EmitConvertOut(il, method.ReturnType, typeof(TResult));
                il.Emit(OpCodes.Ret);
                return (Func<object, TResult>)dm.CreateDelegate(typeof(Func<object, TResult>));
            }
            catch
            {
                return null;
            }
        }

        internal static Action<object, TArg> MakeInstanceAction1<TArg>(MethodInfo method)
        {
            if (method == null || method.IsStatic || method.ContainsGenericParameters || method.DeclaringType == null || method.DeclaringType.IsValueType
                || method.ReturnType != typeof(void))
                return null;
            var ps = method.GetParameters();
            if (ps.Length != 1 || !ValidateWriteType(typeof(TArg), ps[0].ParameterType))
                return null;

            try
            {
                var dm = new DynamicMethod(
                    $"FastAct1_{method.DeclaringType.Name}_{method.Name}",
                    typeof(void),
                    new[] { typeof(object), typeof(TArg) },
                    method.DeclaringType,
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, method.DeclaringType);
                il.Emit(OpCodes.Ldarg_1);
                EmitConvertIn(il, typeof(TArg), ps[0].ParameterType);
                il.Emit(method.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, method);
                il.Emit(OpCodes.Ret);
                return (Action<object, TArg>)dm.CreateDelegate(typeof(Action<object, TArg>));
            }
            catch
            {
                return null;
            }
        }

        private static bool ValidateReadType(Type sourceType, Type targetType)
        {
            if (sourceType == typeof(void) || targetType == typeof(void)) return false;
            if (sourceType == targetType) return true;
            if (sourceType.IsValueType) return !targetType.IsValueType && targetType.IsAssignableFrom(sourceType);
            if (targetType.IsValueType) return false;
            return targetType.IsAssignableFrom(sourceType)
                || sourceType.IsAssignableFrom(targetType)
                || (sourceType.IsInterface && !targetType.IsSealed)
                || (targetType.IsInterface && !sourceType.IsSealed);
        }

        private static bool ValidateWriteType(Type sourceType, Type targetType)
        {
            if (sourceType == typeof(void) || targetType == typeof(void)) return false;
            if (sourceType == targetType) return true;
            if (targetType.IsValueType) return !sourceType.IsValueType && sourceType.IsAssignableFrom(targetType);
            if (sourceType.IsValueType) return false;
            return targetType.IsAssignableFrom(sourceType)
                || sourceType.IsAssignableFrom(targetType)
                || (sourceType.IsInterface && !targetType.IsSealed)
                || (targetType.IsInterface && !sourceType.IsSealed);
        }

        private static void EmitConvertOut(ILGenerator il, Type sourceType, Type targetType)
        {
            if (sourceType == targetType) return;
            if (sourceType.IsValueType)
                il.Emit(OpCodes.Box, sourceType);
            else if (!targetType.IsAssignableFrom(sourceType))
                il.Emit(OpCodes.Castclass, targetType);
        }

        private static void EmitConvertIn(ILGenerator il, Type sourceType, Type targetType)
        {
            if (sourceType == targetType) return;
            if (targetType.IsValueType)
                il.Emit(OpCodes.Unbox_Any, targetType);
            else if (!targetType.IsAssignableFrom(sourceType))
                il.Emit(OpCodes.Castclass, targetType);
        }
    }
}
