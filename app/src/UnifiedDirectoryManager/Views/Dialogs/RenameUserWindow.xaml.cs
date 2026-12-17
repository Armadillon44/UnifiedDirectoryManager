using System.ComponentModel;
using System.Windows;
using UnifiedDirectoryManager.ViewModels;

namespace UnifiedDirectoryManager.Views.Dialogs;

public partial class RenameUserWindow : Window
{
    public RenameUserWindow()
    {
        InitializeComponent();
        this.FixLazyRender();
        Loaded += async (_, _) =>
        {
            if (DataContext is not RenameUserViewModel vm) return;
            await vm.LoadAsync();
            // A rename usually starts from the last name: a marriage, a correction.
            LastNameBox.Focus();
            LastNameBox.SelectAll();
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // A rename is not cancellable once it is writing: closing mid-way would leave the operator not knowing
        // which names changed. The check and the writes are short, so the window simply waits.
        if (DataContext is RenameUserViewModel { IsBusy: true }) e.Cancel = true;
        base.OnClosing(e);
    }
}
