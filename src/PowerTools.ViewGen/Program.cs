// Out-of-process EF5 view generator: runs the (parallel) EF6 view engine and emits an EF5 Views.cs
// whose hashes are computed with the inbox System.Data.Entity routines, so the EF5 runtime accepts it.
using System;
using System.Collections.Generic;
using System.Data.Entity.Core.Metadata.Edm;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Ef5 = System.Data.Mapping;
using Ef5Md = System.Data.Metadata.Edm;
using Ef6 = System.Data.Entity.Core.Mapping;

internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            string edmx = null, output = null, format = "ef5", lang = "cs", context = null;
            for (var i = 0; i + 1 < args.Length; i += 2)
            {
                if (args[i] == "--edmx") edmx = args[i + 1];
                else if (args[i] == "--out") output = args[i + 1];
                else if (args[i] == "--format") format = args[i + 1];
                else if (args[i] == "--lang") lang = args[i + 1];
                else if (args[i] == "--context") context = args[i + 1];
            }

            if (edmx == null || output == null)
            {
                Console.Error.WriteLine("usage: PowerTools.ViewGen --edmx <file> --out <file> [--format ef5|ef6 --lang cs|vb --context <type>]");
                return 2;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var runtime = XDocument.Load(edmx, LoadOptions.None).Descendants().First(e => e.Name.LocalName == "Runtime");
            Func<string, string, XmlReader> reader = (container, child) =>
                runtime.Elements().First(e => e.Name.LocalName == container)
                    .Elements().First(e => e.Name.LocalName == child).CreateReader();

            // The inbox collections are only needed for the hashes; build them while the EF6 engine works.
            var ef5 = format == "ef5";
            var connection = Environment.GetEnvironmentVariable("POWERTOOLS_VIEWGEN_CONN");
            var dbTask = string.IsNullOrEmpty(connection) ? null : Task.Run(() => SchemaCheck.Load(connection));
            Action report = () => ReportSchemaCheck(dbTask, runtime);
            var inbox = ef5 ? Task.Run(() =>
            {
                var edm5 = new Ef5Md.EdmItemCollection(new[] { reader("ConceptualModels", "Schema") });
                var store5 = new Ef5Md.StoreItemCollection(new[] { reader("StorageModels", "Schema") });
                var map5 = new Ef5.StorageMappingItemCollection(edm5, store5, new[] { reader("Mappings", "Mapping") });
                var asm5 = typeof(Ef5.StorageMappingItemCollection).Assembly;
                var containerType = asm5.GetType("System.Data.Mapping.StorageEntityContainerMapping", true);
                var items = (System.Collections.IEnumerable)typeof(Ef5Md.ItemCollection).GetMethod("GetItems", Type.EmptyTypes)
                    .MakeGenericMethod(containerType).Invoke(map5, null);
                object container = items.Cast<object>().Single();
                var visitor = asm5.GetType("System.Data.Mapping.MetadataMappingHasherVisitor", true);
                var closure = (string)visitor.GetMethod("GetMappingClosureHash", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                    .Invoke(null, new object[] { map5.MappingVersion, container });
                return new InboxInfo
                {
                    ClosureHash = closure,
                    Version = map5.MappingVersion,
                    EdmContainer = ((Ef5Md.EntityContainer)containerType.GetProperty("EdmEntityContainer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).GetValue(container)).Name,
                    StoreContainer = ((Ef5Md.EntityContainer)containerType.GetProperty("StorageEntityContainer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).GetValue(container)).Name,
                };
            }) : null;

            var edm6 = new EdmItemCollection(new[] { reader("ConceptualModels", "Schema") });
            var store6 = new StoreItemCollection(new[] { reader("StorageModels", "Schema") });
            var map6 = new Ef6.StorageMappingItemCollection(edm6, store6, new[] { reader("Mappings", "Mapping") });
            var errors = new List<EdmSchemaError>();
            var generated = map6.GenerateViews(errors);
            if (errors.Count > 0)
            {
                foreach (var e in errors.Take(20)) Console.Error.WriteLine(e.Message);
                return 3;
            }

            if (!ef5)
            {
                var ef6Views = generated.ToDictionary(v => v.Key.EntityContainer.Name + "." + v.Key.Name, v => v.Value.EntitySql);
                var code = Microsoft.DbContextPackage.Utilities.ViewsCodeGenerator.GenerateCode(
                    lang == "vb" ? System.Data.Entity.Design.LanguageOption.GenerateVBCode : System.Data.Entity.Design.LanguageOption.GenerateCSharpCode,
                    context,
                    map6.ComputeMappingHashValue(),
                    ef6Views);
                File.WriteAllText(output, code, new UTF8Encoding(false));
                Console.WriteLine("views=" + ef6Views.Count + " ms=" + sw.ElapsedMilliseconds);
                report();
                return 0;
            }

            var views = generated
                .Select(v => new KeyValuePair<string, string>(
                    v.Key.EntityContainer.Name + "." + v.Key.Name,
                    v.Value.EntitySql.Replace("\r\n", "\n").Replace("\n", "\r\n")))
                .OrderBy(v => v.Key, StringComparer.Ordinal)
                .ToList();

            var info = inbox.Result;
            var helper = typeof(Ef5.StorageMappingItemCollection).Assembly.GetType("System.Data.Common.Utils.MetadataHelper", true);
            var viewsHash = (string)helper.GetMethod("GenerateHashForAllExtentViewsContent", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                .Invoke(null, new object[] { info.Version, views });

            File.WriteAllText(output, Emit(info, viewsHash, views), new UTF8Encoding(false));
            Console.WriteLine("views=" + views.Count + " closure=" + info.ClosureHash + " viewsHash=" + viewsHash + " ms=" + sw.ElapsedMilliseconds);
            report();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    // A failing check must never fail the generation: it is reported as a warning line.
    private static void ReportSchemaCheck(Task<SchemaCheck.Db> dbTask, XElement runtime)
    {
        if (dbTask == null)
        {
            return;
        }

        try
        {
            var ssdl = runtime.Elements().First(e => e.Name.LocalName == "StorageModels").Elements().First(e => e.Name.LocalName == "Schema");
            foreach (var line in SchemaCheck.Compare(ssdl, dbTask.Result))
            {
                Console.WriteLine(line);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("CHECK|WARN|Controllo modello/DB non eseguito: " + (ex.InnerException ?? ex).Message.Replace("\r", " ").Replace("\n", " "));
        }
    }

    private sealed class InboxInfo
    {
        public string ClosureHash, EdmContainer, StoreContainer;
        public double Version;
    }

    private static string Emit(InboxInfo info, string viewsHash, List<KeyValuePair<string, string>> views)
    {
        var cls = "ViewsForBaseEntitySets" + info.ClosureHash.ToUpperInvariant();
        var sb = new StringBuilder(views.Sum(v => v.Value.Length + 200) + 4096);
        sb.Append("// <auto-generated>\r\n//     Generated by PowerTools.ViewGen. Changes will be lost if the code is regenerated.\r\n// </auto-generated>\r\n\r\n");
        sb.Append("[assembly: System.Data.Mapping.EntityViewGenerationAttribute(typeof(Edm_EntityMappingGeneratedViews.").Append(cls).Append("))]\r\n\r\n");
        sb.Append("namespace Edm_EntityMappingGeneratedViews\r\n{\r\n");
        sb.Append("    public sealed class ").Append(cls).Append(" : System.Data.Mapping.EntityViewContainer\r\n    {\r\n");
        sb.Append("        public ").Append(cls).Append("()\r\n        {\r\n");
        sb.Append("            this.EdmEntityContainerName = \"").Append(info.EdmContainer).Append("\";\r\n");
        sb.Append("            this.StoreEntityContainerName = \"").Append(info.StoreContainer).Append("\";\r\n");
        sb.Append("            this.HashOverMappingClosure = \"").Append(info.ClosureHash).Append("\";\r\n");
        sb.Append("            this.HashOverAllExtentViews = \"").Append(viewsHash).Append("\";\r\n");
        sb.Append("            this.ViewCount = ").Append(views.Count.ToString(CultureInfo.InvariantCulture)).Append(";\r\n        }\r\n\r\n");
        sb.Append("        protected override System.Collections.Generic.KeyValuePair<string, string> GetViewAt(int index)\r\n        {\r\n            switch (index)\r\n            {\r\n");
        for (var i = 0; i < views.Count; i++)
        {
            sb.Append("                case ").Append(i).Append(": return GetView").Append(i).Append("();\r\n");
        }

        sb.Append("                default: throw new System.IndexOutOfRangeException();\r\n            }\r\n        }\r\n");
        for (var i = 0; i < views.Count; i++)
        {
            sb.Append("\r\n        private static System.Collections.Generic.KeyValuePair<string, string> GetView").Append(i).Append("()\r\n        {\r\n");
            sb.Append("            return new System.Collections.Generic.KeyValuePair<string, string>(");
            Literal(sb, views[i].Key);
            sb.Append(", ");
            Literal(sb, views[i].Value);
            sb.Append(");\r\n        }\r\n");
        }

        sb.Append("    }\r\n}\r\n");
        return sb.ToString();
    }

    // Escaped (not verbatim) so that source-control line-ending normalization cannot change the view text and its hash.
    private static void Literal(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4")); else sb.Append(c);
                    break;
            }
        }

        sb.Append('"');
    }
}
