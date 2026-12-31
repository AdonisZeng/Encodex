using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Encodex.Models;

/// <summary>A named category of file extensions shown as a collapsible block
/// in the configuration tab.</summary>
public class ExtensionGroup : ObservableObject
{
    public string Name { get; }
    public string Symbol { get; }
    public ObservableCollection<ExtensionOption> Extensions { get; }

    public int SelectedCount => Extensions.Count(e => e.IsSelected);
    public string SelectedCountText => $"{SelectedCount}/{Extensions.Count}";

    public ExtensionGroup(string name, IEnumerable<ExtensionOption> extensions, string symbol = "Tag24")
    {
        Name = name;
        Symbol = symbol;
        Extensions = new ObservableCollection<ExtensionOption>(extensions);
        foreach (var option in Extensions)
            option.PropertyChanged += OnOptionPropertyChanged;
        Extensions.CollectionChanged += OnExtensionsCollectionChanged;
    }

    private void OnExtensionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (ExtensionOption option in e.OldItems)
                option.PropertyChanged -= OnOptionPropertyChanged;
        }
        if (e.NewItems != null)
        {
            foreach (ExtensionOption option in e.NewItems)
                option.PropertyChanged += OnOptionPropertyChanged;
        }
        NotifyCounts();
    }

    private void OnOptionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExtensionOption.IsSelected))
            NotifyCounts();
    }

    private void NotifyCounts()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectedCountText));
    }
}
