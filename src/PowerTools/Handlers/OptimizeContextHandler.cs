// Copyright (c) Microsoft Open Technologies, Inc. All rights reserved. See License.txt in the project root for license information.
namespace Microsoft.DbContextPackage.Handlers
{
    using System;
    using System.Collections.Generic;
    using System.Data.Entity.Design;
    using System.Data.Mapping;
    using System.Data.Metadata.Edm;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Threading.Tasks;
    using System.Windows.Forms;
    using EnvDTE;
    using Microsoft.DbContextPackage.Extensions;
    using Microsoft.DbContextPackage.Resources;
    using Microsoft.DbContextPackage.Utilities;
    using Microsoft.VisualStudio.Shell.Design;
    using Microsoft.VisualStudio.Shell.Interop;
    using VSLangProj;
    using Task = System.Threading.Tasks.Task;

    internal class OptimizeContextHandler
    {
        private readonly DbContextPackage _package;
        private volatile List<string> _checkLines;

        public OptimizeContextHandler(DbContextPackage package)
        {
            DebugCheck.NotNull(package);

            _package = package;
        }

        public void OptimizeContext(dynamic context)
        {
            VisualStudio.Shell.ThreadHelper.ThrowIfNotOnUIThread();
            Type contextType = context.GetType();

            try
            {
                var selectedItem = _package.DTE2.SelectedItems.Item(1);
                var selectedItemExtension = (string)selectedItem.ProjectItem.Properties.Item("Extension").Value;
                var languageOption = selectedItemExtension == FileExtensions.CSharp
                    ? LanguageOption.GenerateCSharpCode
                    : LanguageOption.GenerateVBCode;
                var objectContext = DbContextPackage.GetObjectContext(context);
                var baseFileName = contextType.Name;

                var isEf5 = GetEntityFrameworkVersion(contextType) < new Version(6, 0);
                object contextObject = context;
                var connectionString = GetConnectionString(context);

                Action<string> slowPath = null;
                if (isEf5)
                {
                    var mappingCollection = (StorageMappingItemCollection)objectContext.MetadataWorkspace.GetItemCollection(DataSpace.CSSpace);
                    slowPath = viewsPath => GenerateWithInboxEF5(languageOption, baseFileName, mappingCollection, viewsPath);
                }

                OptimizeContextCore(
                    languageOption,
                    baseFileName,
                    selectedItem,
                    viewsPath =>
                    {
                        var edmxPath = Path.Combine(Path.GetTempPath(), "PowerTools_" + Guid.NewGuid().ToString("N") + ".edmx");
                        try
                        {
                            try
                            {
                                ViewGenRunner.WriteEdmx(contextObject, edmxPath);
                            }
                            catch (Exception ex) when (slowPath != null)
                            {
                                // EdmxWriter only supports code-first models.
                                Trace.WriteLine("[EFPowerTools] EdmxWriter failed, using the standard generator: " + ex.Message);
                                slowPath(viewsPath);
                                return;
                            }

                            GenerateFast(edmxPath, isEf5, languageOption, contextType.FullName, viewsPath, slowPath, connectionString);
                        }
                        finally
                        {
                            TryDelete(edmxPath);
                        }
                    });
            }
            catch (Exception ex)
            {
                _package.LogError(Strings.Optimize_ContextError(contextType.Name), ex);
            }
        }

        public void OptimizeEdmx(string inputPath)
        {
            VisualStudio.Shell.ThreadHelper.ThrowIfNotOnUIThread();
            DebugCheck.NotEmpty(inputPath);

            var baseFileName = Path.GetFileNameWithoutExtension(inputPath);

            try
            {
                var selectedItem = _package.DTE2.SelectedItems.Item(1);
                var project = selectedItem.ProjectItem.ContainingProject;
                var languageOption = project.CodeModel.Language == CodeModelLanguageConstants.vsCMLanguageCSharp
                    ? LanguageOption.GenerateCSharpCode
                    : LanguageOption.GenerateVBCode;
                var ef6Reference = ((VSProject)project.Object).References.Cast<Reference>().FirstOrDefault(
                    r => r.Name.EqualsIgnoreCase("EntityFramework")
                        && Version.Parse(r.Version) >= new Version(6, 0)
                        && r.PublicKeyToken.EqualsIgnoreCase("b77a5c561934e089"));
                var isEf5 = ef6Reference == null;
                var contextTypeName = isEf5 ? null : selectedItem.ProjectItem.GetDefaultNamespace() + "." + GetContainerName(inputPath);

                Action<string> slowPath = null;
                if (isEf5)
                {
                    slowPath = viewsPath => GenerateWithInboxEF5(
                        languageOption, baseFileName, new EdmxUtility(inputPath).GetMappingCollection(), viewsPath);
                }

                OptimizeContextCore(
                    languageOption,
                    baseFileName,
                    selectedItem,
                    viewsPath => GenerateFast(inputPath, isEf5, languageOption, contextTypeName, viewsPath, slowPath, null));
            }
            catch (Exception ex)
            {
                _package.LogError(Strings.Optimize_EdmxError(baseFileName), ex);
            }
        }

        private void OptimizeContextCore(
            LanguageOption languageOption,
            string baseFileName,
            SelectedItem selectedItem,
            Action<string> generateAction)
        {
            VisualStudio.Shell.ThreadHelper.ThrowIfNotOnUIThread();
            DebugCheck.NotEmpty(baseFileName);

            _checkLines = null;

            // TODO: don't use Windows.Forms.Timer?
            var progressTimer = new Timer { Interval = 1000 };

            try
            {
                var selectedItemPath = (string)selectedItem.ProjectItem.Properties.Item("FullPath").Value;
                var viewsFileName = baseFileName
                    + ".Views"
                    + ((languageOption == LanguageOption.GenerateCSharpCode)
                        ? FileExtensions.CSharp
                        : FileExtensions.VisualBasic);
                var viewsPath = Path.Combine(
                    Path.GetDirectoryName(selectedItemPath),
                    viewsFileName);

                var tempPath = viewsPath + ".tmp";

                _package.DTE2.SourceControl.CheckOutItemIfNeeded(viewsPath);

                var progress = 1;
                progressTimer.Tick += (sender, e) =>
                    {
                        VisualStudio.Shell.ThreadHelper.ThrowIfNotOnUIThread();
                        _package.DTE2.StatusBar.Progress(true, string.Empty, progress, 100);
                        progress = progress == 100 ? 1 : progress + 1;
                        _package.DTE2.StatusBar.Text = Strings.Optimize_Begin(baseFileName);
                    };

                progressTimer.Start();

                // TODO: rewrite using async/await

#pragma warning disable VSTHRD110 // Observe result of async calls
#pragma warning disable VSTHRD105 // Avoid method overloads that assume TaskScheduler.Current
                Task.Factory.StartNew(
#pragma warning restore VSTHRD105 // Avoid method overloads that assume TaskScheduler.Current
                        () =>
                        {
                            generateAction(tempPath);
                        })
                    .ContinueWith(
                        t =>
                        {
                            VisualStudio.Shell.ThreadHelper.ThrowIfNotOnUIThread();
                            progressTimer.Stop();
                            _package.DTE2.StatusBar.Progress(false);

                            if (t.IsFaulted)
                            {
                                File.Delete(tempPath);
                                _package.LogError(Strings.Optimize_Error(baseFileName), t.Exception);

                                return;
                            }

                            var checks = _checkLines;
                            if (checks != null && checks.Count > 0)
                            {
                                _package.LogCheckResults(checks);

                                if (checks.Exists(c => !c.StartsWith("CHECK|OK|", StringComparison.Ordinal)))
                                {
                                    var answer = System.Windows.Forms.MessageBox.Show(
                                        "Sono state rilevate incongruenze tra modello e DB (dettagli nella finestra Output, riquadro \"EF Power Tools\").\r\n\r\n"
                                        + "SI = ignora e genera le entities\r\nNO = annulla la generazione",
                                        "EF Power Tools",
                                        System.Windows.Forms.MessageBoxButtons.YesNo,
                                        System.Windows.Forms.MessageBoxIcon.Warning);

                                    if (answer != System.Windows.Forms.DialogResult.Yes)
                                    {
                                        File.Delete(tempPath);
                                        _package.DTE2.StatusBar.Text = "Generazione annullata: incongruenze modello/DB";

                                        return;
                                    }
                                }
                            }

                            File.Copy(tempPath, viewsPath, true);
                            File.Delete(tempPath);

                            selectedItem.ProjectItem.ContainingProject.ProjectItems.AddFromFile(viewsPath);
                            _package.DTE2.ItemOperations.OpenFile(viewsPath);

                            _package.DTE2.StatusBar.Text = Strings.Optimize_End(baseFileName, Path.GetFileName(viewsPath));
                        },
                        TaskScheduler.FromCurrentSynchronizationContext());
#pragma warning restore VSTHRD110 // Observe result of async calls
            }
            catch
            {
                progressTimer.Stop();
                _package.DTE2.StatusBar.Progress(false);

                throw;
            }
        }

        private static string GetConnectionString(dynamic context)
        {
            try
            {
                return (string)context.Database.Connection.ConnectionString;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void GenerateFast(
            string edmxPath,
            bool isEf5,
            LanguageOption languageOption,
            string contextTypeName,
            string viewsPath,
            Action<string> slowPath,
            string connectionString)
        {
            var visualBasic = languageOption == LanguageOption.GenerateVBCode;

            // The EF5 format is only emitted for C#; EF5 + VB keeps the standard generator.
            if (isEf5 && visualBasic)
            {
                slowPath(viewsPath);
                return;
            }

            try
            {
                _checkLines = ViewGenRunner.Run(edmxPath, viewsPath, isEf5, visualBasic, contextTypeName, connectionString);
            }
            catch (Exception ex) when (slowPath != null)
            {
                Trace.WriteLine("[EFPowerTools] Fast generation failed, using the standard generator: " + ex.Message);
                slowPath(viewsPath);
            }
        }

        private static void GenerateWithInboxEF5(
            LanguageOption languageOption,
            string baseFileName,
            StorageMappingItemCollection mappingCollection,
            string viewsPath)
        {
            var errors = new EntityViewGenerator(languageOption).GenerateViews(mappingCollection, viewsPath);
            errors.HandleErrors(Strings.Optimize_SchemaError(baseFileName));
        }

        private static string GetContainerName(string edmxPath)
        {
            var conceptual = System.Xml.Linq.XDocument.Load(edmxPath).Descendants()
                .First(e => e.Name.LocalName == "ConceptualModels");
            return (string)conceptual.Descendants().First(e => e.Name.LocalName == "EntityContainer").Attribute("Name");
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
        }

        private static Version GetEntityFrameworkVersion(Type contextType)
        {
            DebugCheck.NotNull(contextType);

            // The EntityFramework version is the one of the assembly defining DbContext, not of the context's own assembly.
            while (contextType != null && contextType.FullName != "System.Data.Entity.DbContext")
            {
                contextType = contextType.BaseType;
            }

            return contextType == null ? new Version(6, 0) : contextType.Assembly.GetName().Version;
        }
    }
}