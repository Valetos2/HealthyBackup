using System.Collections.ObjectModel;

namespace BackupArchiver;

// A non-visual page selection model. The real grids live in _activeTaskGridHost;
// a native TabControl must not reserve hidden tab strip/page space at all.
internal sealed class TaskPageSelection
{
    public sealed class PagesCollection : Collection<TabPage>
    {
        private readonly TaskPageSelection _owner;
        internal PagesCollection(TaskPageSelection owner) => _owner = owner;

        protected override void InsertItem(int index, TabPage item)
        {
            base.InsertItem(index, item);
            if (_owner.SelectedTab is null) _owner.SelectedTab = item;
        }

        protected override void ClearItems()
        {
            _owner.SelectedTab = null;
            base.ClearItems();
        }
    }

    private TabPage? _selected;
    public TaskPageSelection() => TabPages = new PagesCollection(this);
    public PagesCollection TabPages { get; }
    public bool Enabled { get; set; } = true;
    public event EventHandler? SelectedIndexChanged;

    public TabPage? SelectedTab
    {
        get => _selected;
        set
        {
            if (value is not null && !TabPages.Contains(value))
                throw new ArgumentException("TabPage is not part of this selection model.", nameof(value));
            if (ReferenceEquals(_selected, value)) return;
            _selected = value;
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    // Preserve callsites that grouped changes to the old TabControl.
    public void SuspendLayout() { }
    public void ResumeLayout() { }
}
