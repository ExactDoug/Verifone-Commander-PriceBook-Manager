// -----------------------------------------------------------------------
// <copyright file="ImportPageVm.cs" company="Shubham Gogna">
// Copyright (c) Shubham Gogna
// </copyright>
// -----------------------------------------------------------------------

namespace VerifoneCommander.PriceBookManager.DesktopApp.ViewModels
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using CommunityToolkit.Mvvm.ComponentModel;
    using CommunityToolkit.Mvvm.Input;
    using CommunityToolkit.Mvvm.Messaging;
    using Microsoft.Extensions.Logging;
    using VerifoneCommander.PriceBookManager.Core.Import;
    using VerifoneCommander.PriceBookManager.Core.Models;
    using VerifoneCommander.PriceBookManager.DesktopApp.Models;

    public partial class ImportPageVm : PageVm, IRecipient<LoginStateChangedMessage>
    {
        private readonly ICachingSapphireClient sapphireClient;

        private ImportResult lastResult;

        // Bumped on every login-state change (logout, mode switch, new login). A preview
        // or batch is only valid for the generation it was created in.
        private int sessionGeneration;

        [ObservableProperty]
        private ObservableCollection<ImportRowVm> rows = new ObservableCollection<ImportRowVm>();

        [ObservableProperty]
        private string fileName;

        [ObservableProperty]
        private string fileError;

        [ObservableProperty]
        private bool hasResult;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
        private bool isBusy;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
        private int importableCount;

        [ObservableProperty]
        private int warningCount;

        [ObservableProperty]
        private int errorCount;

        public ImportPageVm(
            IUiThreadDispatcher uiThreadDispatcher,
            IMessenger messenger,
            ILogger logger,
            ICachingSapphireClient sapphireClient)
            : base(uiThreadDispatcher, messenger, logger)
        {
            this.sapphireClient = sapphireClient ?? throw new ArgumentNullException(nameof(sapphireClient));

            this.ImportCommand = new AsyncRelayCommand(
                this.ImportAsync,
                () => this.ImportableCount > 0 && !this.IsBusy);

            this.Messenger.Register<LoginStateChangedMessage>(this);
        }

        public override string Name => "Import";

        // Import
        public override int SymbolCode => 0xE8B5;

        public IRelayCommand ImportCommand { get; }

        public bool CanImport => this.ImportableCount > 0 && !this.IsBusy;

        public string ImportButtonText => $"Import {this.ImportableCount} valid row(s)";

        void IRecipient<LoginStateChangedMessage>.Receive(LoginStateChangedMessage message)
        {
            // Invalidate synchronously so no in-flight parse or batch can act on the old session.
            Interlocked.Increment(ref this.sessionGeneration);
            Task.Run(async () => await this.DispatchOnUiThreadAsync(this.ClearPreview).ConfigureAwait(false));
        }

        public async Task LoadCsvAsync(string sourceName, string content)
        {
            var generation = Volatile.Read(ref this.sessionGeneration);

            await this.DispatchOnUiThreadAsync(() =>
            {
                this.IsBusy = true;
                this.FileName = sourceName;
                this.FileError = null;
            }).ConfigureAwait(false);

            //// For thread safety: No access to bindable object properties beyond this point.

            ImportResult result;
            try
            {
                var departments = await this.sapphireClient.GetDepartmentsAsync(default).ConfigureAwait(false);

                // Case-insensitive: a human-authored CSV may not match the controller's
                // department-name casing exactly.
                var departmentsByName = departments
                    .GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var csvRows = CsvReader.Parse(content);
                result = PluImportParser.Parse(csvRows, departmentsByName);
            }
            catch (Exception ex)
            {
                this.Logger.LogError(ex, "Failed to parse the import file");

                await this.DispatchOnUiThreadAsync(() =>
                {
                    this.IsBusy = false;
                    this.HasResult = false;
                    this.SetInfoBar(InfoBarSeverity.Error, $"Could not read the file: {ex.Message}");
                }).ConfigureAwait(false);

                return;
            }

            var rowVms = result.Rows
                .Select(r => new ImportRowVm
                {
                    LineNumber = r.LineNumber,
                    Upc = r.Upc,
                    Modifier = r.Modifier,
                    Description = r.Description,
                    DepartmentName = r.DepartmentName,
                    Price = r.Price,
                    Status = r.Status.ToString(),
                    Message = r.Message,
                })
                .ToList();

            await this.DispatchOnUiThreadAsync(() =>
            {
                // The session changed while parsing: the result was built against another
                // backend's IDs, so discard it.
                if (generation != Volatile.Read(ref this.sessionGeneration))
                {
                    this.IsBusy = false;
                    return;
                }

                this.lastResult = result;
                this.Rows = new ObservableCollection<ImportRowVm>(rowVms);
                this.ImportableCount = result.ImportableCount;
                this.WarningCount = result.WarningCount;
                this.ErrorCount = result.ErrorCount;
                this.HasResult = true;
                this.IsBusy = false;

                if (result.HasFileErrors)
                {
                    this.FileError = string.Join(" ", result.FileErrors);
                    this.SetInfoBar(InfoBarSeverity.Error, this.FileError);
                }
                else
                {
                    this.SetInfoBar(
                        InfoBarSeverity.Informational,
                        $"{result.Rows.Count} row(s): {result.ImportableCount} importable, {result.WarningCount} with warnings, {result.ErrorCount} error(s).");
                }
            }).ConfigureAwait(false);
        }

        private void ClearPreview()
        {
            this.lastResult = null;
            this.Rows = new ObservableCollection<ImportRowVm>();
            this.ImportableCount = 0;
            this.WarningCount = 0;
            this.ErrorCount = 0;
            this.HasResult = false;
            this.FileName = null;
            this.FileError = null;
            this.IsBusy = false;
        }

        private async Task ImportAsync(CancellationToken cancellationToken)
        {
            var generation = Volatile.Read(ref this.sessionGeneration);

            var importable = this.lastResult?.Rows
                .Where(r => r.Status != ImportRowStatus.Error && r.Plu != null)
                .ToList() ?? new List<ImportRow>();

            if (importable.Count == 0)
            {
                return;
            }

            await this.DispatchOnUiThreadAsync(() => this.IsBusy = true).ConfigureAwait(false);

            //// For thread safety: No access to bindable object properties beyond this point.

            var successCount = 0;
            var failCount = 0;
            var aborted = false;
            var cancelled = false;

            foreach (var row in importable)
            {
                // Stop (do not continue against a different session/backend) if the
                // login state or mode changed since the operator confirmed.
                if (generation != Volatile.Read(ref this.sessionGeneration))
                {
                    aborted = true;
                    break;
                }

                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await this.sapphireClient.UpdatePriceLookUpAsync(row.Plu, cancellationToken).ConfigureAwait(false);
                    successCount++;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    this.Logger.LogError(ex, "Failed to import UPC {Upc} modifier {Modifier}", row.Plu.Ean13, row.Plu.Modifier);
                    failCount++;
                }

                var done = successCount + failCount;
                await this.DispatchOnUiThreadAsync(() =>
                    this.SetInfoBar(InfoBarSeverity.Informational, $"Importing… {done}/{importable.Count}")).ConfigureAwait(false);
            }

            var localSuccess = successCount;
            var localFail = failCount;
            var localAborted = aborted || generation != Volatile.Read(ref this.sessionGeneration);
            var localCancelled = cancelled;

            await this.DispatchOnUiThreadAsync(() =>
            {
                this.IsBusy = false;

                // Clear the preview so the same file cannot be imported twice by accident.
                this.lastResult = null;
                this.Rows = new ObservableCollection<ImportRowVm>();
                this.ImportableCount = 0;
                this.WarningCount = 0;
                this.ErrorCount = 0;
                this.HasResult = false;

                if (localAborted)
                {
                    this.SetInfoBar(
                        InfoBarSeverity.Warning,
                        $"Import stopped because the session or mode changed. {localSuccess} item(s) were written before it stopped; {localFail} failed. Re-preview the file before importing again.");
                }
                else if (localCancelled)
                {
                    this.SetInfoBar(
                        InfoBarSeverity.Warning,
                        $"Import cancelled. {localSuccess} item(s) were written; {localFail} failed.");
                }
                else if (localFail == 0)
                {
                    var target = App.IsMockMode ? "mock data" : "the live POS";
                    this.SetInfoBar(InfoBarSeverity.Success, $"Imported {localSuccess} item(s) to {target}.");
                }
                else
                {
                    this.SetInfoBar(
                        InfoBarSeverity.Warning,
                        $"Imported {localSuccess} item(s); {localFail} failed (see log).");
                }
            }).ConfigureAwait(false);
        }

        partial void OnIsBusyChanged(bool value) => this.OnPropertyChanged(nameof(this.CanImport));

        partial void OnImportableCountChanged(int value)
        {
            this.OnPropertyChanged(nameof(this.CanImport));
            this.OnPropertyChanged(nameof(this.ImportButtonText));
        }
    }

#pragma warning disable SA1402 // File may only contain a single type

    public sealed class ImportRowVm
    {
        public int LineNumber { get; set; }

        public string Upc { get; set; }

        public string Modifier { get; set; }

        public string Description { get; set; }

        public string DepartmentName { get; set; }

        public string Price { get; set; }

        public string Status { get; set; }

        public string Message { get; set; }
    }
}
