using FolderRewind.Models;
using FolderRewind.Services;
using FolderRewind.History.Application;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FolderRewind.Views.Settings
{
    public sealed partial class DataManagementControl : UserControl
    {
        private readonly SettingsPresentationLifetime _presentation = new();
        internal DeferredSettingsSection TemplatesSection { get; } = new();
        internal DeferredSettingsSection MigrationSection { get; } = new();

        private void UpdatePresentationBindings() => _presentation.UpdateBindings(Bindings.Update);

        internal void DeactivatePresentation()
        {
            _presentation.Deactivate();
            OnMigrationUnloaded(this, new RoutedEventArgs());
            Bindings.StopTracking();
        }

        private void EnsureSection(DeferredSettingsSection section, SettingsSection kind)
        {
            if (!_presentation.IsActive) return;
            System.Threading.Tasks.Task? initialization = null;
            _presentation.UpdateBindings(() =>
            {
                initialization = ViewModel.InitializeSectionAsync(kind);
                section.Create();
                Bindings.Update();
                ApplyDeferredCardStyles();
            });
            if (kind == SettingsSection.Migration) OnMigrationLoaded(this, new RoutedEventArgs());
            TaskObserver.Observe(initialization ?? System.Threading.Tasks.Task.CompletedTask, nameof(DataManagementControl));
        }


        private void ApplyDeferredCardStyles()
        {
            SettingsDeferredContent.ApplyCardStyles(MigrationBody, MigrationExpander);
            SettingsDeferredContent.ApplyCardStyles(TemplatesBody, TemplatesExpander);
        }

        private void RefreshCreatedSections()
        {
            if (TemplatesSection.IsCreated) EnsureSection(TemplatesSection, SettingsSection.Templates);
            if (MigrationSection.IsCreated) EnsureSection(MigrationSection, SettingsSection.Migration);
        }

        private void OnTemplatesExpanded(object? sender, object e) => EnsureSection(TemplatesSection, SettingsSection.Templates);

        private void OnMigrationExpanded(object? sender, object e) => EnsureSection(MigrationSection, SettingsSection.Migration);

        public SettingsPageViewModel ViewModel { get; private set; } = null!;

        public MigrationViewModel Migration { get; } = new();
        private void OnActionRowSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is not StackPanel panel) return;
            var required = panel.Children.OfType<FrameworkElement>().Sum(child => child.DesiredSize.Width)
                + panel.Spacing * Math.Max(0, panel.Children.Count - 1);
            panel.Orientation = required > e.NewSize.Width + 1 ? Orientation.Vertical : Orientation.Horizontal;
        }

        public DataManagementControl()
        {
            this.InitializeComponent();
            Unloaded += (_, _) => DeactivatePresentation();
        }

        public void SetViewModel(SettingsPageViewModel viewModel)
        {
            ViewModel = viewModel;
            _presentation.Activate();
            UpdatePresentationBindings();
            RefreshCreatedSections();
        }

        private void OnExportConfigClick(object sender, RoutedEventArgs e)
            => OpenMigration(new(MigrationWizardMode.Export, DataMigrationScope.Configuration));
        private void OnOpenRecipes(object sender, RoutedEventArgs e)
            => NavigationService.NavigateTo("Recipes");

        private void OnMigrationStatusClosed(InfoBar sender, InfoBarClosedEventArgs args) => Migration.HasReport = false;

        private void ShowInfoBar(string message, InfoBarSeverity severity)
        {
            if (!_presentation.IsActive) return;
            Migration.HasReport = true;
            _presentation.UpdateBindings(() => { MigrationSection.Create(); Bindings.Update(); ApplyDeferredCardStyles(); });
            MigrationStatusBar.Message = message;
            MigrationStatusBar.Severity = severity;
            MigrationStatusBar.IsOpen = true;
        }
    }
}
