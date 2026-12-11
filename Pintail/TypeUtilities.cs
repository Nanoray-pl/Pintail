using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;

namespace Nanoray.Pintail
{
    internal static class TypeUtilities
    {

        /// <summary>
        /// Controls how the target interface should compare to the proxy interface.
        /// </summary>
        internal enum MethodTypeAssignability
        {
            /// <summary>
            /// It is sufficient if the target typed can be assigned to the proxy type.
            /// </summary>
            AssignTo,

            /// <summary>
            /// It is sufficient if the target type can be assigned from the proxy type.
            /// </summary>
            AssignFrom,

            /// <summary>
            /// This type should exactly match the other type. Assigning to/from is not appropriate.
            /// </summary>
            Exact
        }

        internal enum MethodTypeMatchingPart { ReturnType, Parameter }
        internal enum MatchingTypesResult { False, IfProxied, Assignable, Exact }
        // Assignable is not currently supported.
        internal enum PositionConversion { Proxy, Assignable, Exact }

        internal static MatchingTypesResult AreTypesMatching(
            Type targetType,
            Type proxyType,
            MethodTypeAssignability assignability,
            ProxyManagerEnumMappingBehavior enumMappingBehavior,
            ProxyManagerInputMappingBehavior inputMappingBehavior,
            ImmutableHashSet<Type> assumeMappableIfRecursed,
            ConcurrentDictionary<string, List<Type>> interfaceMappabilityCache,
            bool includePrivate,
            bool reversed
        )
        {
            // Exact match, don't need to look further.
            if (proxyType == targetType)
                return MatchingTypesResult.Exact;

            if (targetType.IsGenericMethodParameter != proxyType.IsGenericMethodParameter)
                return MatchingTypesResult.False;

            if (targetType.IsByRef != proxyType.IsByRef)
                return MatchingTypesResult.False;

            var targetTypeGenericArguments = targetType.GetGenericArguments();
            var proxyTypeGenericArguments = proxyType.GetGenericArguments();
            if (targetTypeGenericArguments.Length != proxyTypeGenericArguments.Length)
                return MatchingTypesResult.False;

            // toss the by ref ness? Not sure here.
            if (targetType.IsByRef && proxyType.IsByRef)
            {
                targetType = targetType.GetNonRefType();
                proxyType = proxyType.GetNonRefType();
            }

            if (proxyType.IsEnum && targetType.IsEnum)
            {
                if (proxyType.IsGenericParameter && targetType.IsGenericParameter)
                    return MatchingTypesResult.IfProxied;

                // If the backing types don't match, don't try to proxy.
                if (proxyType.GetEnumUnderlyingType() != targetType.GetEnumUnderlyingType())
                    return MatchingTypesResult.False;

                // No need to check the enum values here, don't build them.
                if (enumMappingBehavior == ProxyManagerEnumMappingBehavior.ThrowAtRuntime)
                    return MatchingTypesResult.IfProxied;

                var proxyEnumRawValues = proxyType.GetEnumerableEnumValues().Select(e => Convert.ChangeType(e, proxyType.GetEnumUnderlyingType())).ToHashSet();
                var targetEnumRawValues = targetType.GetEnumerableEnumValues().Select(e => Convert.ChangeType(e, proxyType.GetEnumUnderlyingType())).ToHashSet();
                switch (enumMappingBehavior)
                {
                    case ProxyManagerEnumMappingBehavior.Strict:
                        return proxyEnumRawValues == targetEnumRawValues ? MatchingTypesResult.IfProxied : MatchingTypesResult.False;
                    case ProxyManagerEnumMappingBehavior.AllowAdditive:
                        return proxyEnumRawValues.IsSubsetOf(targetEnumRawValues) ? MatchingTypesResult.IfProxied : MatchingTypesResult.False;
                }
            }

            if (proxyType.IsArray && targetType.IsArray)
                return (MatchingTypesResult)Math.Min((int)AreTypesMatching(targetType.GetElementType()!, proxyType.GetElementType()!, assignability, enumMappingBehavior, inputMappingBehavior, assumeMappableIfRecursed, interfaceMappabilityCache, includePrivate, reversed), (int)MatchingTypesResult.IfProxied);

            // check mismatched generics.
            if (proxyType.IsGenericMethodParameter)
                return targetType.GenericParameterPosition == proxyType.GenericParameterPosition ? MatchingTypesResult.Exact : MatchingTypesResult.False;

            if (proxyType.IsAssignableTo(typeof(Delegate)) != targetType.IsAssignableTo(typeof(Delegate)))
                return MatchingTypesResult.False;

            // not convinced this works well for ref/out params????
            //if (typeA.IsAssignableFrom(typeB))
            //    return MatchingTypesResult.Assignable;

            // The boxing/unboxing bug probably isn't gone either.
            if (targetType.IsInterface)
            {
                if (assumeMappableIfRecursed.Contains(targetType))
                    return MatchingTypesResult.IfProxied; // we will need to double check this later.
                if (CanInterfaceBeMapped(targetType, proxyType, delegateCheck: false, enumMappingBehavior, inputMappingBehavior, assignability, assumeMappableIfRecursed, interfaceMappabilityCache, includePrivate, reversed))
                    return MatchingTypesResult.IfProxied;
                return MatchingTypesResult.False;
            }
            if (proxyType.IsInterface)
            {
                if (assumeMappableIfRecursed.Contains(proxyType))
                    return MatchingTypesResult.IfProxied; // we will need to double check this later.
                if (CanInterfaceBeMapped(targetType, proxyType, delegateCheck: false, enumMappingBehavior, inputMappingBehavior, assignability, assumeMappableIfRecursed, interfaceMappabilityCache, includePrivate, reversed))
                    return MatchingTypesResult.IfProxied;
                return MatchingTypesResult.False;
            }

            bool proxyIsDelegate = proxyType.IsAssignableTo(typeof(Delegate));
            bool targetIsDelegate = targetType.IsAssignableTo(typeof(Delegate));

            if (proxyIsDelegate != targetIsDelegate)
                return MatchingTypesResult.False;
            if (proxyIsDelegate)
            {
                if (assumeMappableIfRecursed.Contains(proxyType))
                    return MatchingTypesResult.IfProxied;
                if (CanInterfaceBeMapped(targetType, proxyType, delegateCheck: true, enumMappingBehavior, inputMappingBehavior, assignability, assumeMappableIfRecursed, interfaceMappabilityCache, includePrivate, reversed))
                    return MatchingTypesResult.IfProxied;
                return MatchingTypesResult.False;
            }

            if (targetTypeGenericArguments.Length == 0)
                return MatchingTypesResult.False;

            var matchingTypesResult = MatchingTypesResult.Exact;

            if (!(proxyType.IsAssignableTo(typeof(Delegate)) && targetType.IsAssignableTo(typeof(Delegate))))
            {
                if (!targetType.IsGenericTypeDefinition && !proxyType.IsGenericTypeDefinition)
                {
                    var genericTargetType = targetType.GetGenericTypeDefinition();
                    var genericProxyType = proxyType.GetGenericTypeDefinition();
                    switch (AreTypesMatching(genericTargetType, genericProxyType, assignability, enumMappingBehavior, inputMappingBehavior, assumeMappableIfRecursed, interfaceMappabilityCache, includePrivate, reversed))
                    {
                        case MatchingTypesResult.Exact:
                        case MatchingTypesResult.Assignable:
                            break;
                        case MatchingTypesResult.IfProxied:
                            matchingTypesResult = (MatchingTypesResult)Math.Min((int)matchingTypesResult, (int)MatchingTypesResult.IfProxied);
                            break;
                        case MatchingTypesResult.False:
                            return MatchingTypesResult.False;
                    }
                }
            }
            for (int i = 0; i < targetTypeGenericArguments.Length; i++)
            {
                switch (AreTypesMatching(targetTypeGenericArguments[i], proxyTypeGenericArguments[i], assignability, enumMappingBehavior, inputMappingBehavior, assumeMappableIfRecursed, interfaceMappabilityCache, includePrivate, reversed))
                {
                    case MatchingTypesResult.Exact:
                    case MatchingTypesResult.Assignable:
                        break;
                    case MatchingTypesResult.IfProxied:
                        matchingTypesResult = (MatchingTypesResult)Math.Min((int)matchingTypesResult, (int)MatchingTypesResult.IfProxied);
                        break;
                    case MatchingTypesResult.False:
                        return MatchingTypesResult.False;
                }
            }
            return matchingTypesResult;
        }

        [Flags]
        internal enum ParameterFlow
        {
            In = 1 << 0,
            Out = 1 << 1,
            InOut = In | Out
        }

        internal static ParameterFlow GetParameterFlow(ParameterInfo targetParameter, ParameterInfo proxyParameter)
        {
            if (!targetParameter.ParameterType.IsByRef)
                return ParameterFlow.In;
            if (targetParameter.IsOut && proxyParameter.IsOut)
                return ParameterFlow.Out;
            if (targetParameter.IsIn && proxyParameter.IsIn)
                return ParameterFlow.In;
            return ParameterFlow.InOut;
        }

        internal static bool CanBeRoundTripped(Type type)
        {
            return !type.GetNonRefType().IsAssignableTo(typeof(Delegate));
        }


        internal static PositionConversion?[]? MatchProxyMethod(
            MethodInfo targetMethod,
            MethodInfo proxyMethod,
            ProxyManagerEnumMappingBehavior enumMappingBehavior,
            ProxyManagerInputMappingBehavior inputMappingBehavior,
            ImmutableHashSet<Type> assumeMappableIfRecursed,
            ConcurrentDictionary<string, List<Type>> interfaceMappabilityCache,
            bool includePrivate,
            bool reversed
        )
        {
            // checking if `targetMethod` matches `proxyMethod`
            var proxyMethodParameters = proxyMethod.GetParameters();
            var proxyMethodGenericArguments = proxyMethod.GetGenericArguments();

            if (targetMethod.Name != proxyMethod.Name)
                return null;
            if (targetMethod.GetGenericArguments().Length != proxyMethodGenericArguments!.Length)
                return null;
            var mParameters = targetMethod.GetParameters();
            if (mParameters.Length != proxyMethodParameters!.Length)
                return null;
            var positionConversions = new PositionConversion?[mParameters.Length + 1]; // 0 = return type; n + 1 = parameter position n

            var returnTypeResult = AreTypesMatching(targetMethod.ReturnType, proxyMethod.ReturnType, MethodTypeAssignability.AssignFrom, enumMappingBehavior, inputMappingBehavior, assumeMappableIfRecursed, interfaceMappabilityCache, includePrivate, reversed);
            if (returnTypeResult == MatchingTypesResult.False && inputMappingBehavior == ProxyManagerInputMappingBehavior.AllowRoundTrip && reversed && CanBeRoundTripped(targetMethod.ReturnType))
                returnTypeResult = AreTypesMatching(targetMethod.ReturnType, proxyMethod.ReturnType, MethodTypeAssignability.AssignTo, enumMappingBehavior, inputMappingBehavior, assumeMappableIfRecursed, interfaceMappabilityCache, includePrivate, reversed);

            switch (returnTypeResult)
            {
                case MatchingTypesResult.False:
                    return null;
                case MatchingTypesResult.Exact:
                case MatchingTypesResult.Assignable:
                    break;
                case MatchingTypesResult.IfProxied:
                    positionConversions[0] = PositionConversion.Proxy;
                    break;
            }

            for (int i = 0; i < mParameters.Length; i++)
            {
                var targetParameterType = mParameters[i].ParameterType;

                MatchingTypesResult Match(MethodTypeAssignability assignability)
                    => AreTypesMatching(targetParameterType, proxyMethodParameters[i].ParameterType, assignability, enumMappingBehavior, inputMappingBehavior, assumeMappableIfRecursed, interfaceMappabilityCache, includePrivate, reversed);

                var parameterFlow = GetParameterFlow(mParameters[i], proxyMethodParameters[i]);
                var parameterResult = MatchingTypesResult.Exact;

                if (parameterFlow.HasFlag(ParameterFlow.In))
                {
                    var inResult = Match(MethodTypeAssignability.AssignTo);
                    if (inResult == MatchingTypesResult.False && inputMappingBehavior == ProxyManagerInputMappingBehavior.AllowRoundTrip && !reversed && CanBeRoundTripped(targetParameterType))
                        inResult = Match(MethodTypeAssignability.AssignFrom);
                    parameterResult = (MatchingTypesResult)Math.Min((int)parameterResult, (int)inResult);
                }

                if (parameterFlow.HasFlag(ParameterFlow.Out))
                {
                    var outResult = Match(MethodTypeAssignability.AssignFrom);
                    if (outResult == MatchingTypesResult.False && inputMappingBehavior == ProxyManagerInputMappingBehavior.AllowRoundTrip && reversed && CanBeRoundTripped(targetParameterType))
                        outResult = Match(MethodTypeAssignability.AssignTo);
                    parameterResult = (MatchingTypesResult)Math.Min((int)parameterResult, (int)outResult);
                }

                switch (parameterResult)
                {
                    case MatchingTypesResult.False:
                        return null;
                    case MatchingTypesResult.Exact:
                    case MatchingTypesResult.Assignable:
                        break;
                    case MatchingTypesResult.IfProxied:
                        positionConversions[i + 1] = PositionConversion.Proxy;
                        break;
                }
            }

            // method matched
            return positionConversions;
        }

        // This recursion might be dangerous. I'm not sure.
        // TODO: figure out what else I need to do for recursion to avoid infinite loops.
        internal static bool CanInterfaceBeMapped(
            Type target,
            Type proxy,
            bool delegateCheck,
            ProxyManagerEnumMappingBehavior enumMappingBehavior,
            ProxyManagerInputMappingBehavior inputMappingBehavior,
            MethodTypeAssignability assignability,
            ImmutableHashSet<Type> assumeMappableIfRecursed,
            ConcurrentDictionary<string, List<Type>> interfaceMappabilityCache,
            bool includePrivate,
            bool reversed
        )
        {
            // If it's just assignable, we can skip the whole reflection logic
            // which can be quite slow.
            switch (assignability)
            {
                case MethodTypeAssignability.AssignTo:
                    if (target.IsAssignableTo(proxy))
                        return true;
                    break;
                case MethodTypeAssignability.AssignFrom:
                    if (target.IsAssignableFrom(proxy))
                        return true;
                    break;
                case MethodTypeAssignability.Exact:
                    if (target == proxy)
                        return true;
                    break;
            }

            // Rule out a few common issues with generics first.
            if (target.IsGenericType != proxy.IsGenericType)
                return false;

            if (target.IsGenericType && proxy.IsGenericType && target.GenericTypeArguments.Length != proxy.GenericTypeArguments.Length)
                return false;

            // check the cache.
            string cachekey = $"{target.AssemblyQualifiedName ?? $"{target.Assembly.GetName().FullName}??{target.Namespace}??{target.Name}"}@@{enumMappingBehavior:D}@@{assignability:D}@@{inputMappingBehavior:D}@@{(reversed && inputMappingBehavior == ProxyManagerInputMappingBehavior.AllowRoundTrip ? 1 : 0)}"; //sometimes AssemblyQualifiedName is null
            if (interfaceMappabilityCache.TryGetValue(cachekey, out List<Type>? types))
            {
                if (types.Contains(proxy))
                    return true;
            }

            // Figure out groupby...
            var toAssignToMethods = assignability == MethodTypeAssignability.AssignTo ? target.FindInterfaceMethods(includePrivate) : proxy.FindInterfaceMethods(includePrivate);
            var toAssignFromMethods = (assignability == MethodTypeAssignability.AssignTo ? proxy.FindInterfaceMethods(includePrivate) : target.FindInterfaceMethods(includePrivate)).ToList();

            HashSet<MethodInfo> foundMethods = new();

            // To avoid infinite recursion, avoid checking myself.
            assumeMappableIfRecursed = assumeMappableIfRecursed.Add(target).Add(proxy);

            foreach (var assignToMethod in toAssignToMethods)
            {
                if (delegateCheck && assignToMethod.Name != "Invoke")
                    continue;

                foreach (var assignFromMethod in toAssignFromMethods)
                {
                    if (delegateCheck && assignFromMethod.Name != "Invoke")
                        continue;

                    // For AssignTo, methods are matched the other way around and thus reversed is flipped.
                    if (MatchProxyMethod(assignFromMethod, assignToMethod, enumMappingBehavior, inputMappingBehavior, assumeMappableIfRecursed, interfaceMappabilityCache, includePrivate, assignability == MethodTypeAssignability.AssignTo ? !reversed : reversed) is not null)
                    {
                        foundMethods.Add(assignFromMethod);
                        goto NextMethod;
                    }
                }

                // allow default method implementations
                if (!assignToMethod.IsAbstract && assignToMethod.DeclaringType?.IsInterface == true)
                {
                    // if there is method named exactly the same, with the same number of arguments, then it's probably an unsupported situation
                    // don't use a default impl then, as users may not be able to figure out why their method is not being called
                    if (!toAssignFromMethods.Any(m => m.Name == assignToMethod.Name && m.GetParameters().Select(p => p.Name).SequenceEqual(assignToMethod.GetParameters().Select(p => p.Name))))
                        goto NextMethod;
                }

                return false;
                NextMethod:;
            }

            if (assignability == MethodTypeAssignability.Exact)
            {
                foundMethods.SymmetricExceptWith(toAssignFromMethods);
                if (foundMethods.Count != 0)
                    return false;
            }

            types ??= new();
            types.Add(proxy);

            interfaceMappabilityCache[cachekey] = types;
            return true;
        }

        internal static IEnumerable<MethodInfo> FindInterfaceMethods(this Type baseType, bool includePrivate, bool onlyInvokeMethods = false)
        {
            foreach (var method in baseType.GetMethods(BindingFlags.Instance | BindingFlags.Public | (includePrivate ? BindingFlags.NonPublic : 0)))
                if (!onlyInvokeMethods || method.Name == "Invoke")
                    yield return method;

            foreach (var interfaceType in baseType.GetInterfaces())
                foreach (var method in interfaceType.FindInterfaceMethods(includePrivate, onlyInvokeMethods))
                    yield return method;
        }

        internal static IEnumerable<KeyValuePair<MethodInfo, PositionConversion?[]>> RankMethods(
            Dictionary<MethodInfo, PositionConversion?[]> candidates,
            MethodInfo proxyMethod
        )
        {
            if (candidates.Count == 1)
                return candidates;

            // Favor methods where the names match.
            var nameMatches = candidates.Where(kvp => AreAllParamNamesMatching(kvp.Key, proxyMethod)).ToList();
            if (nameMatches.Count == 1)
                return nameMatches;
            else if (nameMatches.Count == 0) // No name matches, all will be considered equally.
                nameMatches = candidates.ToList();

            // okay, we seem to have multiple. Let's try ranking them.
            // first ordering by their description length... this sounds dumb, but more specific methods are likely to be better matches
            // grasping at straws here
            nameMatches = nameMatches
                .OrderByDescending(m => m.ToString().Length)
                .ToList();
            nameMatches.Sort((a, b) => CompareTwoMethods(a.Key, b.Key));
            return nameMatches;
        }

        private static bool AreAllParamNamesMatching(MethodInfo target, MethodInfo proxy)
            => target.GetParameters().Zip(proxy.GetParameters(), (a, b) => (a, b)).All((pair) => pair.a.Name == pair.b.Name);

        /// <summary>
        /// Compares two methods to see which is the "better" overload.
        /// </summary>
        /// <param name="methodA">First method</param>
        /// <param name="methodB">Second method.</param>
        /// <returns>-1 if the first is better, 1 if the second is better.</returns>
        /// <exception cref="AmbiguousMatchException">It is not possible to resolve the two.</exception>
        /// <remarks>A method is considered better if all of its parameters' types can be assigned to
        /// the other method's params and there's at least one param that's "better".</remarks>
        private static int CompareTwoMethods(MethodInfo methodA, MethodInfo methodB)
        {
            int direction = 0;
            foreach (var (paramA, paramB) in methodA.GetParameters().Zip(methodB.GetParameters()))
            {
                if (paramA.ParameterType == paramB.ParameterType)
                    continue;

                if (paramA.ParameterType.IsAssignableTo(paramB.ParameterType))
                    direction--;
                else if (paramA.ParameterType.IsAssignableFrom(paramB.ParameterType))
                    direction++;
            }

            if (direction == 0)
            {
                if (methodA.DeclaringType == methodB.DeclaringType) // somehow you gave me the same method???
                    return 0;
                if (methodA.DeclaringType!.IsAssignableTo(methodB.DeclaringType))
                    return -1;
                if (methodA.DeclaringType!.IsAssignableFrom(methodB.DeclaringType))
                    return 1;
                return 0;
            }
            return direction;
        }
    }

    internal static class MethodTypeAssignabilityExtensions
    {
        internal static TypeUtilities.MethodTypeAssignability Swap(this TypeUtilities.MethodTypeAssignability assignability)
            => assignability switch
            {
                TypeUtilities.MethodTypeAssignability.AssignTo => TypeUtilities.MethodTypeAssignability.AssignFrom,
                TypeUtilities.MethodTypeAssignability.AssignFrom => TypeUtilities.MethodTypeAssignability.AssignTo,
                TypeUtilities.MethodTypeAssignability.Exact => TypeUtilities.MethodTypeAssignability.Exact,
                _ => throw new ArgumentException("Recieved unexpected enum value!"),
            };
    }
}
