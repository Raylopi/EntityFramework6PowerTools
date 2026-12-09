// Copyright (c) Microsoft Open Technologies, Inc. All rights reserved. See License.txt in the project root for license information.
namespace Microsoft.DbContextPackage.Utilities
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Reflection;
    using System.Text;
    using System.Xml;

    /// <summary>
    /// Runs PowerTools.ViewGen.exe: an out-of-process, parallel view generator built on the optimized EF6 engine.
    /// It runs out of process so its EntityFramework.dll never clashes with the one loaded by Visual Studio.
    /// </summary>
    internal static class ViewGenRunner
    {
        public static string ExePath
        {
            get
            {
                return Path.Combine(
                    Path.GetDirectoryName(typeof(ViewGenRunner).Assembly.Location),
                    "ViewGen",
                    "PowerTools.ViewGen.exe");
            }
        }

        /// <summary>
        /// Serializes the model of a code-first DbContext (EF5 or EF6) to an EDMX file using the
        /// EdmxWriter of the EntityFramework assembly the context was built with.
        /// </summary>
        public static void WriteEdmx(object context, string edmxPath)
        {
            var type = context.GetType();
            while (type != null && type.FullName != "System.Data.Entity.DbContext")
            {
                type = type.BaseType;
            }

            if (type == null)
            {
                throw new NotSupportedException("The context does not derive from DbContext.");
            }

            var writer = type.Assembly.GetType("System.Data.Entity.Infrastructure.EdmxWriter", true);
            var writeEdmx = writer.GetMethod("WriteEdmx", new[] { type, typeof(XmlWriter) });

            using (var xml = XmlWriter.Create(edmxPath, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
            {
                try
                {
                    writeEdmx.Invoke(null, new object[] { context, xml });
                }
                catch (TargetInvocationException ex)
                {
                    throw ex.InnerException;
                }
            }
        }

        /// <returns>Model/database check lines (CHECK|level|message) printed by the generator.</returns>
        public static List<string> Run(string edmxPath, string viewsPath, bool ef5, bool visualBasic, string contextTypeName, string connectionString)
        {
            var exe = ExePath;
            if (!File.Exists(exe))
            {
                throw new FileNotFoundException("PowerTools.ViewGen.exe not found.", exe);
            }

            var args = new StringBuilder()
                .Append("--edmx \"").Append(edmxPath).Append("\" --out \"").Append(viewsPath)
                .Append("\" --format ").Append(ef5 ? "ef5" : "ef6")
                .Append(" --lang ").Append(visualBasic ? "vb" : "cs");

            if (contextTypeName != null)
            {
                args.Append(" --context \"").Append(contextTypeName).Append('"');
            }

            var startInfo = new ProcessStartInfo(exe, args.ToString())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardErrorEncoding = Encoding.UTF8,
            };

            if (!string.IsNullOrEmpty(connectionString))
            {
                // Environment variable instead of an argument: keeps credentials out of the process command line.
                startInfo.EnvironmentVariables["POWERTOOLS_VIEWGEN_CONN"] = connectionString;
            }

            var checks = new List<string>();
            var errors = new StringBuilder();
            using (var process = new Process { StartInfo = startInfo })
            {
                process.OutputDataReceived += (s, e) =>
                {
                    if (e.Data != null && e.Data.StartsWith("CHECK|", StringComparison.Ordinal))
                    {
                        lock (checks)
                        {
                            checks.Add(e.Data);
                        }
                    }
                };
                process.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data != null)
                    {
                        lock (errors)
                        {
                            errors.AppendLine(e.Data);
                        }
                    }
                };
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                process.WaitForExit();

                if (process.ExitCode != 0)
                {
                    throw new InvalidOperationException("PowerTools.ViewGen failed (" + process.ExitCode + "): " + errors);
                }
            }

            lock (checks)
            {
                return checks;
            }
        }
    }
}
