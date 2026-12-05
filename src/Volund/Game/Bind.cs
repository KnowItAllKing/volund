using System;
using System.Reflection;
using HarmonyLib;
using Volund.Checking;
using Volund.Registry;

namespace Volund.Game
{
    internal static class Bind
    {
        internal static GameField<TOwner, TValue> Field<TOwner, TValue>(FieldDependency entry) => new GameField<TOwner, TValue>(entry);
        internal static GameStaticField<TValue> StaticField<TValue>(FieldDependency entry) => new GameStaticField<TValue>(entry);
        internal static GameMethod<TDelegate> Method<TDelegate>(MethodDependency entry) where TDelegate : Delegate => new GameMethod<TDelegate>(entry);
        internal static GameMethod<TDelegate> GenericMethod<TDelegate, TArgument>(MethodDependency entry) where TDelegate : Delegate =>
            new GameMethod<TDelegate>(entry, typeof(TArgument));

        internal static Func<TArgument, TResult> Constructor<TArgument, TResult>(MethodDependency entry)
        {
            var constructor = Resolved<ConstructorInfo>(entry);
            if (constructor.DeclaringType != typeof(TResult))
                throw new DependencyUnavailableException(entry, "the constructor belongs to a different type.");
            var arg = System.Linq.Expressions.Expression.Parameter(typeof(TArgument));
            return System.Linq.Expressions.Expression.Lambda<Func<TArgument, TResult>>(
                System.Linq.Expressions.Expression.New(constructor, arg), arg).Compile();
        }

        internal static Func<TFirst, TSecond, TResult> Constructor<TFirst, TSecond, TResult>(MethodDependency entry)
        {
            var constructor = Resolved<ConstructorInfo>(entry);
            if (constructor.DeclaringType != typeof(TResult))
                throw new DependencyUnavailableException(entry, "the constructor belongs to a different type.");
            var first = System.Linq.Expressions.Expression.Parameter(typeof(TFirst));
            var second = System.Linq.Expressions.Expression.Parameter(typeof(TSecond));
            return System.Linq.Expressions.Expression.Lambda<Func<TFirst, TSecond, TResult>>(
                System.Linq.Expressions.Expression.New(constructor, first, second), first, second).Compile();
        }

        internal static GameProperty<TValue> Property<TValue>(PropertyDependency entry) => new GameProperty<TValue>(entry);

        internal static GameAccessor<TOwner, TValue> Accessor<TOwner, TValue>(PropertyDependency entry) => new GameAccessor<TOwner, TValue>(entry);

        internal static GameStaticGetter<TValue> StaticGetter<TValue>(PropertyDependency entry) => new GameStaticGetter<TValue>(entry);

        internal static TDelegate Accessor<TDelegate>(PropertyDependency entry, Type valueType, Type owner, bool setter = false) where TDelegate : Delegate
        {
            PropertyInfo property = Resolved<PropertyInfo>(entry);
            ExpectType(entry, valueType, entry.PropertyType, "value");
            if (owner != null) ExpectOwner(entry, owner, property);
            string role = setter ? "setter" : "getter";
            MethodInfo accessor = setter ? property.GetSetMethod(true) : property.GetGetMethod(true);
            if (accessor == null) throw new DependencyUnavailableException(entry, $"the property has no {role}.");
            try
            {
                return (TDelegate)Delegate.CreateDelegate(typeof(TDelegate), null, accessor);
            }
            catch (ArgumentException e)
            {
                throw new DependencyUnavailableException(entry, $"delegate type {typeof(TDelegate).Name} does not fit the {role} ({e.Message}).");
            }
        }

        internal static T Resolved<T>(Dependency entry) where T : class
        {
            if (entry.Resolved is T member) return member;
            throw new DependencyUnavailableException(entry, entry.Resolved == null ? "it did not pass the start-up self-check." : "it resolved to an unexpected member kind.");
        }

        internal static void ExpectType(Dependency entry, Type actual, string declared, string role)
        {
            string formatted = ReflectionView.Format(actual);
            if (formatted != declared)
                throw new DependencyUnavailableException(entry, $"the binding's {role} type {formatted} does not match the declared {declared}.");
        }

        internal static void ExpectOwner(Dependency entry, Type owner, MemberInfo member)
        {
            if (member.DeclaringType != null && !member.DeclaringType.IsAssignableFrom(owner))
                throw new DependencyUnavailableException(entry, $"the binding's owner type {owner.FullName} is not a {member.DeclaringType.FullName}.");
        }
    }

    internal sealed class GameField<TOwner, TValue>
    {
        private readonly FieldDependency _entry;
        private AccessTools.FieldRef<TOwner, TValue> _ref;

        internal GameField(FieldDependency entry) => _entry = entry;

        internal FieldDependency Entry => _entry;

        private AccessTools.FieldRef<TOwner, TValue> Accessor
        {
            get
            {
                if (_ref != null) return _ref;
                FieldInfo f = Bind.Resolved<FieldInfo>(_entry);
                Bind.ExpectType(_entry, typeof(TValue), _entry.FieldType, "value");
                Bind.ExpectOwner(_entry, typeof(TOwner), f);
                return _ref = AccessTools.FieldRefAccess<TOwner, TValue>(f);
            }
        }

        internal void Resolve() => _ = Accessor;
        internal ref TValue Ref(TOwner owner) => ref Accessor(owner);
        internal TValue Get(TOwner owner) => Accessor(owner);
        internal void Set(TOwner owner, TValue value) => Accessor(owner) = value;
    }

    internal sealed class GameStaticField<TValue>
    {
        private readonly FieldDependency _entry;
        private FieldInfo _field;

        internal GameStaticField(FieldDependency entry) => _entry = entry;

        private FieldInfo Field
        {
            get
            {
                if (_field != null) return _field;
                FieldInfo f = Bind.Resolved<FieldInfo>(_entry);
                Bind.ExpectType(_entry, typeof(TValue), _entry.FieldType, "value");
                return _field = f;
            }
        }

        private Func<TValue> _get;

        internal TValue Get()
        {
            if (_get != null) return _get();
            FieldInfo f = Field;
            try
            {
                _get = System.Linq.Expressions.Expression.Lambda<Func<TValue>>(System.Linq.Expressions.Expression.Field(null, f)).Compile();
            }
            catch (Exception)
            {
                _get = () => (TValue)f.GetValue(null);
            }
            return _get();
        }
        internal void Set(TValue value) => Field.SetValue(null, value);
    }

    internal sealed class GameMethod<TDelegate> where TDelegate : Delegate
    {
        private readonly MethodDependency _entry;
        private TDelegate _call;

        private readonly Type _argument;
        internal GameMethod(MethodDependency entry, Type argument = null)
        {
            _entry = entry;
            _argument = argument;
        }

        internal MethodDependency Entry => _entry;

        internal TDelegate Call
        {
            get
            {
                if (_call != null) return _call;
                MethodInfo m = Bind.Resolved<MethodInfo>(_entry);
                if (_argument != null) m = m.MakeGenericMethod(_argument);
                try
                {
                    return _call = (TDelegate)Delegate.CreateDelegate(typeof(TDelegate), null, m);
                }
                catch (ArgumentException e)
                {
                    throw new DependencyUnavailableException(_entry, $"delegate type {typeof(TDelegate).Name} does not fit the method ({e.Message}).");
                }
            }
        }
    }

    internal sealed class GameProperty<TValue>
    {
        private readonly PropertyDependency _entry;
        private PropertyInfo _property;

        internal GameProperty(PropertyDependency entry) => _entry = entry;

        private PropertyInfo Property
        {
            get
            {
                if (_property != null) return _property;
                PropertyInfo p = Bind.Resolved<PropertyInfo>(_entry);
                Bind.ExpectType(_entry, typeof(TValue), _entry.PropertyType, "value");
                return _property = p;
            }
        }

        internal TValue Get(object instance) => (TValue)Property.GetValue(instance);
        internal void Set(object instance, TValue value) => Property.SetValue(instance, value);
    }

    internal sealed class GameAccessor<TOwner, TValue>
    {
        private readonly PropertyDependency _entry;
        private Func<TOwner, TValue> _get;
        private Action<TOwner, TValue> _set;

        internal GameAccessor(PropertyDependency entry) => _entry = entry;

        internal TValue Get(TOwner owner) =>
            (_get ?? (_get = Bind.Accessor<Func<TOwner, TValue>>(_entry, typeof(TValue), typeof(TOwner))))(owner);

        internal void Set(TOwner owner, TValue value) =>
            (_set ?? (_set = Bind.Accessor<Action<TOwner, TValue>>(_entry, typeof(TValue), typeof(TOwner), setter: true)))(owner, value);

        internal void Resolve()
        {
            if (_entry.NeedsGetter && _get == null) _get = Bind.Accessor<Func<TOwner, TValue>>(_entry, typeof(TValue), typeof(TOwner));
            if (_entry.NeedsSetter && _set == null) _set = Bind.Accessor<Action<TOwner, TValue>>(_entry, typeof(TValue), typeof(TOwner), setter: true);
        }
    }

    internal sealed class GameStaticGetter<TValue>
    {
        private readonly PropertyDependency _entry;
        private Func<TValue> _get;

        internal GameStaticGetter(PropertyDependency entry) => _entry = entry;

        internal TValue Get()
        {
            if (_get != null) return _get();
            return (_get = Bind.Accessor<Func<TValue>>(_entry, typeof(TValue), owner: null))();
        }
    }
}
