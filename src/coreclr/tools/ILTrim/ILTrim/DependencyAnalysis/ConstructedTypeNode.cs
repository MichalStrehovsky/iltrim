// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Reflection.Metadata;

using ILCompiler.DependencyAnalysisFramework;

using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace ILCompiler.DependencyAnalysis
{
    /// <summary>
    /// Represents a type that is considered allocated at runtime (e.g. with a "new").
    /// </summary>
    public class ConstructedTypeNode : DependencyNodeCore<NodeFactory>, INodeWithDeferredDependencies
    {
        private readonly EcmaType _type;
        private IReadOnlyCollection<CombinedDependencyListEntry> _conditionalDependencies;

        public ConstructedTypeNode(EcmaType type)
        {
            _type = type;
        }

        public override bool HasConditionalStaticDependencies => _conditionalDependencies.Count > 0;

        void INodeWithDeferredDependencies.ComputeDependencies(NodeFactory factory)
        {
            List<CombinedDependencyListEntry> result = null;

            if (factory.IsModuleTrimmed(_type.Module))
            {
                // Quickly check if going over the virtual slots is worth it for this type.
                bool hasVirtualMethods = false;
                foreach (MethodDesc method in _type.GetAllVirtualMethods())
                {
                    hasVirtualMethods = true;
                    break;
                }

                if (hasVirtualMethods)
                {
                    // For each virtual method slot (e.g. Object.GetHashCode()), check whether the current type
                    // provides an implementation of the virtual method (e.g. SomeFoo.GetHashCode()),
                    // if so, make sure we generate the body.
                    foreach (MethodDesc decl in _type.EnumAllVirtualSlots())
                    {
                        MethodDesc impl = _type.FindVirtualFunctionTargetMethodOnObjectType(decl);

                        // We're only interested in the case when it's implemented on this type.
                        // If the implementation comes from a base type, that's covered by the base type
                        // ConstructedTypeNode.
                        if (impl.OwningType == _type)
                        {
                            // If the slot defining virtual method is used, make sure we generate the implementation method.
                            var ecmaImpl = (EcmaMethod)impl.GetTypicalMethodDefinition();

                            EcmaMethod declDefinition = (EcmaMethod)decl.GetTypicalMethodDefinition();
                            VirtualMethodUseNode declUse = factory.VirtualMethodUse(declDefinition);

                            result ??= new List<CombinedDependencyListEntry>();
                            result.Add(new(
                                factory.MethodDefinition(ecmaImpl.Module, ecmaImpl.Handle),
                                declUse,
                                "Virtual method"));

                            var implHandle = TryGetMethodImplementationHandle(_type, declDefinition);
                            if (!implHandle.IsNil)
                            {
                                result.Add(new(
                                    factory.MethodImplementation(_type.Module, implHandle),
                                    declUse,
                                    "Explicitly implemented virtual method"));
                            }
                        }
                    }
                }
            }

            // For each interface, figure out what implements the individual interface methods on it.
            foreach (DefType intface in _type.RuntimeInterfaces)
            {
                foreach (MethodDesc interfaceMethod in intface.GetAllVirtualMethods())
                {
                    // TODO: static virtual methods (not in the type system yet)
                    if (interfaceMethod.Signature.IsStatic)
                        continue;

                    MethodDesc implMethod = _type.ResolveInterfaceMethodToVirtualMethodOnType(interfaceMethod);
                    if (implMethod != null)
                    {
                        var interfaceMethodDefinition = (EcmaMethod)interfaceMethod.GetTypicalMethodDefinition();
                        VirtualMethodUseNode interfaceMethodUse = factory.VirtualMethodUse(interfaceMethodDefinition);

                        result ??= new List<CombinedDependencyListEntry>();

                        // Interface method implementation provided within the class hierarchy.
                        result.Add(new(factory.VirtualMethodUse((EcmaMethod)implMethod.GetTypicalMethodDefinition()),
                            interfaceMethodUse,
                            "Interface method"));

                        if (factory.IsModuleTrimmed(_type.Module))
                        {
                            MethodImplementationHandle implHandle = TryGetMethodImplementationHandle(_type, interfaceMethodDefinition);
                            if (!implHandle.IsNil)
                            {
                                result.Add(new(factory.MethodImplementation(_type.Module, implHandle),
                                    interfaceMethodUse,
                                    "Explicitly implemented interface method"));
                            }
                        }
                    }
                    else
                    {
                        // Is the implementation provided by a default interface method?
                        var resolution = _type.ResolveInterfaceMethodToDefaultImplementationOnType(interfaceMethod, out implMethod);
                        if (resolution == DefaultInterfaceMethodResolution.DefaultImplementation || resolution == DefaultInterfaceMethodResolution.Reabstraction)
                        {
                            result ??= new List<CombinedDependencyListEntry>();
                            result.Add(new(factory.VirtualMethodUse((EcmaMethod)implMethod.GetTypicalMethodDefinition()),
                                factory.VirtualMethodUse((EcmaMethod)interfaceMethod.GetTypicalMethodDefinition()),
                                "Default interface method"));
                        }
                        else
                        {
                            // TODO: if there's a diamond, we should consider both implementations used
                        }
                    }
                }
            }

            // For each interface, make the interface considered constructed if the interface is used
            foreach (DefType intface in _type.RuntimeInterfaces)
            {
                result ??= new List<CombinedDependencyListEntry>();
                EcmaType interfaceDefinition = (EcmaType)intface.GetTypeDefinition();
                result.Add(new(factory.ConstructedType(interfaceDefinition),
                    factory.InterfaceUse(interfaceDefinition),
                    "Used interface on a constructed type"));
            }

            // TODO: Dataflow annotations check was removed during the port to main.
            // The shared dataflow files have diverged too far. Re-integrating is a future task.

            _conditionalDependencies = result ?? (IReadOnlyCollection<CombinedDependencyListEntry>)Array.Empty<CombinedDependencyListEntry>();
        }

        public override IEnumerable<CombinedDependencyListEntry> GetConditionalStaticDependencies(NodeFactory factory)
        {
            System.Diagnostics.Debug.Assert(_conditionalDependencies != null);
            return _conditionalDependencies;
        }

        public override IEnumerable<DependencyListEntry> GetStaticDependencies(NodeFactory factory)
        {
            // Call GetTypeDefinition in case the base is an instantiated generic type.
            TypeDesc baseType = _type.BaseType?.GetTypeDefinition();
            if (baseType != null)
            {
                yield return new(factory.ConstructedType((EcmaType)baseType), "Base type");
            }
        }

        protected override string GetName(NodeFactory factory)
        {
            return $"{_type} constructed";
        }

        public override bool InterestingForDynamicDependencyAnalysis => false;
        public override bool HasDynamicDependencies => false;
        public override bool StaticDependenciesAreComputed => _conditionalDependencies != null;
        public override IEnumerable<CombinedDependencyListEntry> SearchDynamicDependencies(List<DependencyNodeCore<NodeFactory>> markedNodes, int firstNode, NodeFactory factory) => null;

        private static MethodImplementationHandle TryGetMethodImplementationHandle(EcmaType implementingType, EcmaMethod declMethod)
        {
            MetadataReader reader = implementingType.MetadataReader;

            foreach (MethodImplementationHandle implRecordHandle in reader.GetTypeDefinition(implementingType.Handle).GetMethodImplementations())
            {
                MethodImplementation implRecord = reader.GetMethodImplementation(implRecordHandle);
                if (implementingType.Module.TryGetMethod(implRecord.MethodDeclaration) == declMethod)
                {
                    return implRecordHandle;
                }
            }

            return default;
        }
    }
}
