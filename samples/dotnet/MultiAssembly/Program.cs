extern alias metadataAlias;

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace MultiAssembly
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
            // The REFERENCED library's [ModuleInitializer] (MiniBcl.Boot.Init) must already
            // have run: nothing calls it, so it runs only if the library's `<Module>` .cctor
            // is rooted across the -r boundary. A reference assembly's .cctor is otherwise
            // pulled in by ALLOCATING its declaring type, and `<Module>` is never allocated.
            // Assert it loudly — this gate has no stdout oracle, and a silently-missing
            // registration hook is exactly the failure being covered.
            // (This bucket runs against the mock MiniCorlib, not the real BCL — so the
            // failure path stays on plain Console.WriteLine + a non-zero exit.)
            if (!MiniBcl.Boot.Ready)
            {
                Console.WriteLine("FAIL: library module initializer did not run");
                return 1;
            }
            Console.WriteLine("lib module init: " + MiniBcl.Boot.Banner);

            // List<T> lives in a SEPARATE assembly (MiniCorlib.dll). The
            // transpiler resolves the cross-assembly reference, monomorphizes
            // List<int>/List<string>, and compiles their bodies into the app.
            MiniBcl.List<int> squares = new MiniBcl.List<int>();
            int i = 0;
            while (i < 8)
            {
                squares.Add(i * i);
                i = i + 1;
            }

            // foreach over a collection defined in another assembly.
            int sum = 0;
            foreach (int sq in squares)
            {
                sum = sum + sq;
            }
            Console.WriteLine(squares.Count);
            Console.WriteLine(squares[7]);
            Console.WriteLine(sum);

            MiniBcl.List<string> words = new MiniBcl.List<string>();
            words.Add("multi");
            words.Add("assembly");
            words[0] = "cross";
            string joined = "";
            foreach (string w in words)
            {
                joined = string.Concat(joined, w, " ");
            }
            Console.WriteLine(joined);

            // A second collection from the same library assembly.
            MiniBcl.Stack<int> stack = new MiniBcl.Stack<int>();
            stack.Push(1);
            stack.Push(2);
            stack.Push(3);
            Console.WriteLine(string.Concat(
                stack.Pop().ToString(), stack.Pop().ToString(), stack.Pop().ToString()));

            // A custom attribute DECLARED in the referenced library (MiniBcl.TagAttribute),
            // applied to members DECLARED in that library (MiniBcl.Tagged), is visible from app
            // code across -r via GetCustomAttributes/IsDefined — with ctor args and named args
            // intact. The class is allocated and its method called so it is a fully-emitted
            // (non-opaque) type, which is the shape an app-module-only attribute table would
            // still drop. No stdout oracle here, so assert loudly with a distinct exit code
            // per site.
            MiniBcl.Tagged inst = new MiniBcl.Tagged();
            inst.Field = 7;
            inst.Prop = 9;
            inst.Method();

            Type tt = typeof(MiniBcl.Tagged);
            if (!tt.IsDefined(typeof(MiniBcl.TagAttribute), false))
            {
                Console.WriteLine("FAIL: library type attribute not defined");
                return 2;
            }
            object[] tas = tt.GetCustomAttributes(typeof(MiniBcl.TagAttribute), false);
            if (tas.Length != 1 || !(tas[0] is MiniBcl.TagAttribute ta)
                || ta.Name != "lib-class" || ta.Level != 3)
            {
                Console.WriteLine("FAIL: library type attribute args wrong");
                return 3;
            }

            MethodInfo mi = tt.GetMethod("Method");
            object[] mas = mi.GetCustomAttributes(typeof(MiniBcl.TagAttribute), false);
            if (mas.Length != 1 || !(mas[0] is MiniBcl.TagAttribute mta)
                || mta.Name != "lib-method" || mta.Level != 4)
            {
                Console.WriteLine("FAIL: library method attribute args wrong");
                return 4;
            }

            FieldInfo fi = tt.GetField("Field");
            object[] fas = fi.GetCustomAttributes(typeof(MiniBcl.TagAttribute), false);
            if (fas.Length != 1 || !(fas[0] is MiniBcl.TagAttribute fta)
                || fta.Name != "lib-field" || fta.Level != 1)
            {
                Console.WriteLine("FAIL: library field attribute args wrong");
                return 5;
            }

            PropertyInfo pi = tt.GetProperty("Prop");
            object[] pas = pi.GetCustomAttributes(typeof(MiniBcl.TagAttribute), false);
            if (pas.Length != 1 || !(pas[0] is MiniBcl.TagAttribute pta)
                || pta.Name != "lib-prop" || pta.Level != 2)
            {
                Console.WriteLine("FAIL: library property attribute args wrong");
                return 6;
            }

            Console.WriteLine("lib attr: type " + ta.Name + "/" + ta.Level
                + " method " + mta.Name + "/" + mta.Level
                + " field " + fta.Name + "/" + fta.Level
                + " prop " + pta.Name + "/" + pta.Level);

            // Library reflection targets: types DECLARED in the referenced library,
            // never constructed statically, built late-bound the way a JSON
            // deserializer builds them. LoadShaped<WikiPage>() activates its method
            // type argument and the property lookups name WikiPage, so those targets
            // are recognized; members reached through a helper's returned
            // constructor are preserved by the gate's link.xml. Four Newtonsoft
            // sub-shapes:
            //  (a) parameterless ctor via non-generic Activator.CreateInstance(Type);
            //  (b) population via PropertyInfo.SetValue/GetValue on accessors nothing
            //      calls statically (GameWiki's `{ get; set; } = null!;` members);
            //  (c) a type with NO parameterless ctor via GetConstructor(...).Invoke
            //      (Newtonsoft binds the parameterized ctor — GameWiki.Page);
            //  (d) a library generic specialization named ONLY by a library member
            //      type, constructed off PropertyInfo.PropertyType (the List<Page>
            //      shape: a recognized property's declared type is a known target).
            Type wpt = typeof(MiniBcl.WikiPage);
            object page = LoadShaped<MiniBcl.WikiPage>();
            MiniBcl.WikiPage typedPage = page as MiniBcl.WikiPage;
            if (typedPage == null)
            {
                Console.WriteLine("FAIL: library parameterless reflection ctor");
                return 7;
            }
            PropertyInfo titleProp = wpt.GetProperty("Title");
            titleProp.SetValue(page, "reflected-title");
            if ((string)titleProp.GetValue(page) != "reflected-title")
            {
                Console.WriteLine("FAIL: library property accessors via reflection");
                return 8;
            }
            ConstructorInfo eci = GetCtorShaped<MiniBcl.WikiEntry>(
                new Type[] { typeof(string), typeof(int) });
            if (eci == null)
            {
                Console.WriteLine("FAIL: library parameterized ctor row missing");
                return 9;
            }
            MiniBcl.WikiEntry entry =
                eci.Invoke(new object[] { "lib-entry", 5 }) as MiniBcl.WikiEntry;
            if (entry == null || entry.Name != "lib-entry" || entry.Level != 5)
            {
                Console.WriteLine("FAIL: library parameterized reflection ctor");
                return 10;
            }
            PropertyInfo sectionsProp = wpt.GetProperty("Sections");
            object sections = Activator.CreateInstance(sectionsProp.PropertyType);
            MiniBcl.List<MiniBcl.WikiSection> typedSections =
                sections as MiniBcl.List<MiniBcl.WikiSection>;
            if (typedSections == null)
            {
                Console.WriteLine("FAIL: library specialization ctor via PropertyType");
                return 11;
            }
            typedSections.Add(new MiniBcl.WikiSection());
            sectionsProp.SetValue(page, sections);
            if (typedPage.Sections.Count != 1 || typedPage.Sections[0].Heading != "empty")
            {
                Console.WriteLine("FAIL: library collection property round-trip");
                return 12;
            }
            Console.WriteLine("lib reflection ctor: " + typedPage.Title
                + " entry " + entry.Name + "/" + entry.Level
                + " sections " + typedPage.Sections.Count);

            // Creator-argument types of a library target: List<WikiRef> is named
            // ONLY as WikiChangelog's ctor parameter — no field, property or body
            // names it — and is constructed off ParameterInfo.ParameterType, as a
            // deserializer binding a parameterized creator deserializes each argument
            // at the declared parameter type before the object exists. WikiRef is
            // that type's own type argument; the element the "deserializer" builds
            // needs its ctor and accessors. The creator comes from a helper's
            // result, so these members are preserved explicitly.
            ConstructorInfo cci = GetCtorsShaped<MiniBcl.WikiChangelog>()[0];
            if (cci.GetParameters().Length != 2)
            {
                Console.WriteLine("FAIL: library creator ctor row missing");
                return 13;
            }
            Type refsType = cci.GetParameters()[1].ParameterType;
            object refs = Activator.CreateInstance(refsType);
            if (refs == null)
            {
                Console.WriteLine("FAIL: creator-argument type not constructible");
                return 14;
            }
            Type refItem = refsType.GetGenericArguments()[0];
            object oneRef = Activator.CreateInstance(refItem);
            PropertyInfo targetProp = refItem.GetProperty("Target");
            targetProp.SetValue(oneRef, "w-ref");
            MiniBcl.WikiChangelog changelog =
                cci.Invoke(new object[] { "1.0", refs }) as MiniBcl.WikiChangelog;
            if (changelog == null || changelog.Version != "1.0" || changelog.RefCount != 0)
            {
                Console.WriteLine("FAIL: library creator reflection ctor");
                return 15;
            }
            Console.WriteLine("lib creator args: " + refsType.Name
                + " item " + refItem.Name
                + " target " + (string)targetProp.GetValue(oneRef)
                + " version " + changelog.Version + "/" + changelog.RefCount);

            // Keep LayoutMid reachable only as a type token: its grouped base's
            // canonical owner enters struct ordering without passing through the
            // ordinary field-type closure.
            Type lm = typeof(MiniBcl.LayoutMid);
            Console.WriteLine("lib layout token: " + lm.Name);

            Console.WriteLine("metadata-assembly-begin");
            object firstAssembly = new MetadataAssemblyCollision.Subject<int>();
            Type definition = metadataAlias::MetadataAssemblyCollision.MetadataDefinition.Read();
            Console.WriteLine("lib metadata definition: " + definition.Name
                + " open=" + definition.IsGenericTypeDefinition
                + " constructed=" + firstAssembly.GetType().IsGenericType);
            Console.WriteLine("metadata-assembly-end");
            MetadataCompression.Run();
            if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_LIBRARY_ENUM_ATTRIBUTE") == "1")
                return 0;
            object[] shades = typeof(ShadeTagged).GetCustomAttributes(typeof(NamesTypeAttribute), false);
            Type shade = shades.Length == 1 ? ((NamesTypeAttribute)shades[0]).Type : null;
            Console.WriteLine("lib enum attribute: " + shades.Length + " "
                + (shade is null ? "null" : shade.FullName + " enum=" + shade.IsEnum
                    + " underlying=" + Enum.GetUnderlyingType(shade).Name));
            Console.WriteLine("library enum attribute end");
            object[] qualified = typeof(QualifiedTagged).GetCustomAttributes(typeof(NamesTypeAttribute), false);
            Type qualifiedType = qualified.Length == 1 ? ((NamesTypeAttribute)qualified[0]).Type : null;
            Console.WriteLine("qualified attribute assembly: "
                + (qualifiedType is null ? "null" : qualifiedType.GetElementType().Assembly.FullName.StartsWith("MultiAssemblyAlias,")));
            Console.WriteLine("qualified attribute argument: "
                + (qualifiedType is null ? "null" : qualifiedType.GetElementType().GetGenericArguments()[0].Assembly.FullName.StartsWith("MultiAssemblyAlias,")));
            Console.WriteLine("qualified attribute end");

            if (args.Length != 0 && args[0] == "before-type-scope")
                return 0;
            AssemblyScopeSubset.Run();
            if (args.Length != 0 && args[0] == "before-closed-types")
                return 0;
            AssemblyScopeSubset.RunClosedGenerics();
            int expected = RuntimeFeature.IsDynamicCodeSupported ? 43 : 17;
            int appValue = MiniBcl.FeatureGuards.CanGenerateCode ? MiniBcl.FeatureGuards.GenerateValue(42) : 17;
            Console.WriteLine("feature-guard=" + (appValue == expected) + "/"
                + (MiniBcl.FeatureGuards.LibraryValue() == expected) + "/" + MiniBcl.FeatureGuards.CanInspectMembers);

            Assembly[] snapshot = AppDomain.CurrentDomain.GetAssemblies();
            // CoreCLR returns a covariant RuntimeAssembly[], NativeAOT an exact Assembly[].
            bool typed = RuntimeFeature.IsDynamicCodeSupported || snapshot.GetType() == typeof(Assembly[]);
            Console.WriteLine("assembly snapshot=" + typed + "/" + !ReferenceEquals(snapshot, AppDomain.CurrentDomain.GetAssemblies()));
            Console.WriteLine("assembly discovery=" + Discover(snapshot) + "/" + Discover(AssemblyLoadContext.Default.Assemblies));

            foreach (Assembly assembly in new[] { typeof(Program).Assembly, typeof(MiniBcl.Tagged).Assembly, typeof(object).Assembly })
            {
                AssemblyName[] references = assembly.GetReferencedAssemblies();
                AssemblyName[] again = assembly.GetReferencedAssemblies();
                bool fresh = !ReferenceEquals(references, again)
                    && (references.Length == 0 || !ReferenceEquals(references[0], again[0]));
                Console.WriteLine("references " + assembly.GetName().Name + " " + references.Length + " fresh=" + fresh);
                foreach (AssemblyName reference in references)
                    Console.WriteLine("  " + reference.FullName);
            }
            PseudoAttributes();
            return 0;
        }

        [Serializable]
        private sealed class Record<T>
        {
            [NonSerialized, MiniBcl.Tag("cache")] public int Cached = 1;
            public int Saved = 2;

            public void Update(int ordinary, [In, Out, Optional] ref int value) => value += ordinary;
        }

        private static void PseudoAttributes()
        {
            var type = typeof(Record<int>);
            var cached = type.GetField("Cached");
            var saved = type.GetField("Saved");
            var definition = typeof(Record<>);
#pragma warning disable SYSLIB0050
            Console.WriteLine("serialize fields=" + MiniBcl.FieldContract.ShouldSerialize(cached)
                + "/" + MiniBcl.FieldContract.ShouldSerialize(saved)
                + "/" + MiniBcl.FieldContract.ShouldSerialize(definition.GetField("Cached"))
                + " flags=" + cached.IsNotSerialized + "/" + saved.IsNotSerialized);
            Console.WriteLine("serializable=" + ((type.Attributes & TypeAttributes.Serializable) != 0)
                + "/" + type.IsDefined(typeof(SerializableAttribute), false)
                + "/" + (definition.GetCustomAttribute<SerializableAttribute>() is not null)
                + "/" + type.GetCustomAttributesData().Count);
#pragma warning restore SYSLIB0050
            Console.WriteLine("field attributes=" + cached.GetCustomAttribute<MiniBcl.TagAttribute>().Name
                + "/" + cached.GetCustomAttributesData().Count + "/" + saved.GetCustomAttributesData().Count);
            var parameters = definition.GetMethod("Update").GetParameters();
            var p = parameters[1];
            Console.WriteLine("parameter flags=" + (int)p.Attributes
                + " ordinary=" + parameters[0].GetCustomAttributes(false).Length);
            foreach (object attribute in p.GetCustomAttributes(false))
                Console.WriteLine("parameter attribute=" + attribute.GetType().Name);
            foreach (var row in type.GetMethod("Update").GetParameters()[1].GetCustomAttributesData())
                Console.WriteLine("parameter data=" + row.AttributeType.Name);

            var stored = typeof(MiniBcl.Stored);
            var closed = typeof(MiniBcl.Stored<int>);
            Console.WriteLine("library serializable=" + stored.IsDefined(typeof(SerializableAttribute), false)
                + "/" + (closed.GetCustomAttribute<SerializableAttribute>() is not null)
                + "/" + closed.GetCustomAttributesData().Count);
            var kind = typeof(MiniBcl.StoreKind);
#pragma warning disable SYSLIB0050
            Console.WriteLine("enum serializable=" + ((kind.Attributes & TypeAttributes.Serializable) != 0)
                + "/" + kind.GetCustomAttributes(typeof(SerializableAttribute), false).Length
                + "/" + kind.GetCustomAttributesData().Count);
#pragma warning restore SYSLIB0050
            var libraryDefinition = closed.GetGenericTypeDefinition();
            Console.WriteLine("library definition=" + (libraryDefinition.GetCustomAttribute<SerializableAttribute>() is not null)
                + " serialize payload=" + MiniBcl.FieldContract.ShouldSerializePayload(stored));
        }

        private static bool Discover(IEnumerable<Assembly> assemblies)
        {
            var names = new HashSet<string>();
            int found = 0;
            foreach (Assembly assembly in assemblies)
            {
                string name = assembly.GetName().Name;
                if (!names.Add(name))
                    return false;
                Type expected = name switch
                {
                    "MultiAssembly" => typeof(AssemblyScopeCollision.Box),
                    "MultiAssemblyAlias" => typeof(metadataAlias::AssemblyScopeCollision.Box),
                    "MiniCorlib" => typeof(MiniBcl.Tagged),
                    "System.Private.CoreLib" => typeof(object),
                    _ => null
                };
                if (expected is null)
                    continue;
                if (assembly != expected.Assembly || assembly.GetType(expected.FullName, false) != expected
                    || Array.IndexOf(assembly.GetTypes(), expected) < 0)
                    return false;
                found++;
            }
            return found == 4;
        }

        // A deserializer's LoadDirectObject<T> shape: typeof(T) of the method type
        // argument is a recognized target in each instantiation. The construction
        // itself is the non-generic Activator.CreateInstance(Type) (the generic
        // CreateInstance<T>() lowers inline to `new T()` and would not exercise
        // late-bound construction at all).
        private static object LoadShaped<T>()
        {
            return Activator.CreateInstance(typeof(T));
        }

        private static ConstructorInfo GetCtorShaped<T>(Type[] signature)
        {
            return typeof(T).GetConstructor(signature);
        }

        private static ConstructorInfo[] GetCtorsShaped<T>()
        {
            return typeof(T).GetConstructors();
        }
    }
    [AttributeUsage(AttributeTargets.Class)]
    internal sealed class NamesTypeAttribute : Attribute
    {
        public NamesTypeAttribute(Type type) { Type = type; }

        public Type Type { get; }
    }

    [NamesType(typeof(metadataAlias::MetadataAssemblyCollision.Subject<metadataAlias::MetadataAssemblyCollision.Subject<string>>[]))]
    internal sealed class QualifiedTagged { }

    [NamesType(typeof(MiniBcl.TagShade))]
    internal sealed class ShadeTagged { }
}
