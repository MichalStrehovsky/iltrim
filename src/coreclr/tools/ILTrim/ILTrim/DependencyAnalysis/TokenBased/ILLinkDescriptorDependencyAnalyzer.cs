// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.IO;
using System.Xml;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using static ILCompiler.DependencyAnalysisFramework.DependencyNodeCore<ILCompiler.DependencyAnalysis.NodeFactory>;

namespace ILCompiler.DependencyAnalysis
{
    /// <summary>
    /// Represents an IL Link descriptor based root.
    /// </summary>
    internal class ILLinkDescriptorDependencyAnalyzer : ManifestResourceNode.IManifestResourceDependencyAnalyzer
    {
        private readonly EcmaModule _module;

        public ILLinkDescriptorDependencyAnalyzer(EcmaModule module)
        {
            _module = module;
        }

        public DependencyList GetDependencies(NodeFactory factory, Stream content)
        {
            return DescriptorReader.GetDependencies(
                _module.Context,
                XmlReader.Create(content),
                _module,
                factory.Settings.FeatureSwitches,
                factory);
        }

        /// <summary>
        /// Simple standalone XML descriptor reader.
        /// This was originally based on ProcessLinkerXmlBase but that class has diverged
        /// too far on main to be source-included. This implements the minimal subset needed.
        /// </summary>
        private class DescriptorReader
        {
            private readonly TypeSystemContext _context;
            protected readonly XmlReader _reader;
            private readonly ModuleDesc _owningModule;
            private readonly IReadOnlyDictionary<string, bool> _featureSwitchValues;
            private readonly NodeFactory _factory;
            private DependencyList _dependencies = new DependencyList();

            public static DependencyList GetDependencies(TypeSystemContext context, XmlReader reader, ModuleDesc owningModule,
                IReadOnlyDictionary<string, bool> featureSwitchValues, NodeFactory factory)
            {
                var rdr = new DescriptorReader(context, reader, owningModule, featureSwitchValues, factory);
                rdr.ProcessXml();
                return rdr._dependencies;
            }

            private DescriptorReader(TypeSystemContext context, XmlReader reader, ModuleDesc owningModule,
                IReadOnlyDictionary<string, bool> featureSwitchValues, NodeFactory factory)
            {
                _context = context;
                _reader = reader;
                _owningModule = owningModule;
                _featureSwitchValues = featureSwitchValues;
                _factory = factory;
            }

            private void ProcessXml()
            {
                if (_reader.IsStartElement() && _reader.Name == "linker")
                {
                    if (_reader.IsEmptyElement)
                        return;

                    _reader.Read();
                    while (_reader.IsStartElement())
                    {
                        if (_reader.Name == "assembly")
                        {
                            if (ShouldProcessElement() && !_reader.IsEmptyElement)
                            {
                                _reader.Read();
                                while (_reader.IsStartElement())
                                {
                                    if (_reader.Name == "type")
                                        ProcessType(_owningModule);
                                    else
                                        _reader.Skip();
                                }
                                _reader.ReadEndElement();
                            }
                            else
                            {
                                _reader.Skip();
                            }
                        }
                        else
                        {
                            _reader.Skip();
                        }
                    }
                }
            }

            private bool ShouldProcessElement()
            {
                string feature = _reader.GetAttribute("feature");
                if (string.IsNullOrEmpty(feature))
                    return true;

                string featureValue = _reader.GetAttribute("featurevalue");
                if (string.IsNullOrEmpty(featureValue))
                    return true;

                if (_featureSwitchValues != null &&
                    _featureSwitchValues.TryGetValue(feature, out bool switchValue))
                {
                    return bool.TryParse(featureValue, out bool value) && switchValue == value;
                }

                return true;
            }

            private void ProcessType(ModuleDesc assembly)
            {
                if (ShouldProcessElement())
                {
                    string typeName = _reader.GetAttribute("fullname");

                    List<TypeDesc> types = new List<TypeDesc>();
                    if (typeName.Contains('*'))
                    {
                        typeName = typeName.Replace("*", ".*");
                        var regex = new System.Text.RegularExpressions.Regex(typeName);

                        foreach (var type in assembly.GetAllTypes())
                        {
                            if (type is MetadataType mdType)
                            {
                                string ns = mdType.GetNamespace();
                                string n = mdType.GetName();
                                string fullName = string.IsNullOrEmpty(ns) ? n : $"{ns}.{n}";
                                if (regex.IsMatch(fullName))
                                    types.Add(type);
                            }
                        }

                        if (!_reader.IsEmptyElement)
                            _reader.Skip();
                    }
                    else
                    {
                        TypeDesc type = CustomAttributeTypeNameParser.GetTypeByCustomAttributeTypeName(assembly, typeName, throwIfNotFound: false);
                        if (type == null)
                        {
                            _reader.Skip();
                            return;
                        }

                        ProcessTypeAttributes(!_reader.IsEmptyElement, type);

                        if (!_reader.IsEmptyElement)
                        {
                            _reader.Read();

                            while (_reader.IsStartElement())
                            {
                                if (_reader.Name == "method")
                                {
                                    ProcessMethod(type);
                                }
                                else if (_reader.Name == "field")
                                {
                                    ProcessField(type);
                                }

                                _reader.Skip();
                            }
                        }

                        types.Add(type);
                    }

                    foreach (var type in types)
                    {
                        var ecmaType = (EcmaType)type;
                        if (_factory.IsModuleTrimmed(ecmaType.Module))
                        {
                            _dependencies.Add(_factory.TypeDefinition(ecmaType.Module, ecmaType.Handle),
                                "Type rooted by descriptor");
                            _dependencies.Add(_factory.ConstructedType(ecmaType), "Type rooted by descriptor");
                        }
                    }
                }

                _reader.Skip();
            }

            private void ProcessTypeAttributes(bool hasContent, TypeDesc type)
            {

                string preserve = _reader.GetAttribute("preserve");

                bool preserveMethods = false;
                bool preserveFields = false;

                if ((!hasContent && preserve != "nothing") || (preserve == "all"))
                {
                    preserveFields = true;
                    preserveMethods = true;
                }
                else if (preserve == "fields")
                {
                    preserveFields = true;
                }
                else if (preserve == "methods")
                {
                    preserveMethods = true;
                }

                if (preserveFields)
                {
                    foreach (FieldDesc field in type.GetFields())
                    {
                        ProcessField(field);
                    }
                }

                if (preserveMethods)
                {
                    foreach (MethodDesc method in type.GetMethods())
                    {
                        ProcessMethod(method);
                    }
                }
            }

            private void ProcessField(TypeDesc type)
            {
                string name = _reader.GetAttribute("name");
                if (!string.IsNullOrEmpty(name))
                {
                    foreach (FieldDesc field in type.GetFields())
                    {
                        if (System.Text.Encoding.UTF8.GetString(field.Name) == name)
                        {
                            ProcessField(field);
                            break;
                        }
                    }
                }
            }

            private void ProcessField(FieldDesc field)
            {
                var ecmaField = (EcmaField)field;
                if (_factory.IsModuleTrimmed(ecmaField.Module))
                    _dependencies.Add(_factory.FieldDefinition(ecmaField.Module, ecmaField.Handle),
                        "Field rooted by descriptor");
            }

            private void ProcessMethod(TypeDesc type)
            {
                string name = _reader.GetAttribute("name");
                if (!string.IsNullOrEmpty(name))
                {
                    foreach (MethodDesc method in type.GetMethods())
                    {
                        if (System.Text.Encoding.UTF8.GetString(method.Name) == name)
                        {
                            ProcessMethod(method);
                            break;
                        }
                    }
                }
            }

            private void ProcessMethod(MethodDesc method)
            {
                var ecmaMethod = (EcmaMethod)method;
                if (_factory.IsModuleTrimmed(ecmaMethod.Module))
                    _dependencies.Add(_factory.MethodDefinition(ecmaMethod.Module, ecmaMethod.Handle),
                        "Method rooted by descriptor");
            }
        }
    }
}
