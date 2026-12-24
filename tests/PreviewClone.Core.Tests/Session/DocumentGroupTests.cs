using System.ComponentModel;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;

namespace PreviewClone.Core.Tests.Session;

public sealed class DocumentGroupTests
{
    private static PreviewDocument Doc(string name) => new(new ImageDocState(), $@"C:\pictures\{name}.jpg");

    private static (DocumentGroup Group, PreviewDocument[] Docs) GroupOf(int count)
    {
        var group = new DocumentGroup();
        var docs = Enumerable.Range(0, count).Select(i => Doc($"img{i}")).ToArray();
        foreach (var doc in docs)
        {
            group.Add(doc, activate: false);
        }

        return (group, docs);
    }

    /// <summary>The documented invariant: the active item is selected, or the selection is empty.</summary>
    private static void AssertInvariant(DocumentGroup group)
    {
        if (group.SelectedItemIds.Count > 0)
        {
            Assert.NotNull(group.ActiveItemId);
            Assert.Contains(group.ActiveItemId!.Value, group.SelectedItemIds);
        }

        if (group.Items.Count > 0)
        {
            Assert.NotNull(group.ActiveItem);
        }
        else
        {
            Assert.Null(group.ActiveItemId);
            Assert.Empty(group.SelectedItemIds);
        }
    }

    [Fact]
    public void NewGroup_IsEmpty()
    {
        var id = Guid.NewGuid();
        var group = new DocumentGroup(id);

        Assert.Equal(id, group.GroupId);
        Assert.Empty(group.Items);
        Assert.Null(group.ActiveItemId);
        Assert.Null(group.ActiveItem);
        Assert.Empty(group.SelectedItemIds);
        Assert.False(group.IsMultiSelection);
    }

    [Fact]
    public void FirstDocument_IsActivatedAndSelectedEvenWithoutActivate()
    {
        var group = new DocumentGroup();
        var doc = Doc("a");

        group.Add(doc, activate: false);

        Assert.Same(doc, group.ActiveItem);
        Assert.Equal([doc.Id], group.SelectedItemIds);
        AssertInvariant(group);
    }

    [Fact]
    public void Add_WithActivate_ReplacesSelection()
    {
        var (group, docs) = GroupOf(2);
        var added = Doc("new");

        group.Add(added);

        Assert.Same(added, group.ActiveItem);
        Assert.Equal([added.Id], group.SelectedItemIds);
        Assert.Equal(docs[0].Id, group.Items[0].Id);
    }

    [Fact]
    public void Add_WithoutActivate_KeepsActiveItem()
    {
        var (group, docs) = GroupOf(3);

        Assert.Same(docs[0], group.ActiveItem);
        Assert.Equal([docs[0].Id], group.SelectedItemIds);
    }

    [Fact]
    public void Insert_PlacesDocumentAtIndex()
    {
        var (group, docs) = GroupOf(2);
        var inserted = Doc("mid");

        group.Insert(1, inserted, activate: false);

        Assert.Equal([docs[0], inserted, docs[1]], group.Items);
        Assert.Equal(1, group.IndexOf(inserted.Id));
    }

    [Fact]
    public void AddingTheSameDocumentTwice_Throws()
    {
        var (group, docs) = GroupOf(1);

        Assert.Throws<ArgumentException>(() => group.Add(docs[0]));
    }

    [Fact]
    public void SelectReplace_SelectsOnlyThatItem()
    {
        var (group, docs) = GroupOf(3);
        group.SelectAll();

        group.Select(docs[2].Id);

        Assert.Equal([docs[2].Id], group.SelectedItemIds);
        Assert.Same(docs[2], group.ActiveItem);
        AssertInvariant(group);
    }

    [Fact]
    public void Toggle_AddsAndActivates()
    {
        var (group, docs) = GroupOf(3);

        group.Select(docs[2].Id, SelectionModifier.Toggle);

        Assert.True(group.IsMultiSelection);
        Assert.Equal(new HashSet<Guid> { docs[0].Id, docs[2].Id }, group.SelectedItemIds.ToHashSet());
        Assert.Same(docs[2], group.ActiveItem);
        Assert.Equal([docs[0], docs[2]], group.SelectedItems);
        AssertInvariant(group);
    }

    [Fact]
    public void ToggleOffActiveItem_ActivatesNearestSelectedPreferringFollowing()
    {
        var (group, docs) = GroupOf(5);
        group.Select(docs[0].Id);
        group.Select(docs[4].Id, SelectionModifier.Toggle);
        group.Select(docs[2].Id, SelectionModifier.Toggle);

        // docs[0] and docs[4] are both two positions away from docs[2]: the following item wins the tie.
        group.Select(docs[2].Id, SelectionModifier.Toggle);

        Assert.Same(docs[4], group.ActiveItem);
        Assert.Equal(new HashSet<Guid> { docs[0].Id, docs[4].Id }, group.SelectedItemIds.ToHashSet());
        AssertInvariant(group);
    }

    [Fact]
    public void ToggleOffLastSelectedItem_LeavesSelectionEmptyAndActiveUnchanged()
    {
        var (group, docs) = GroupOf(2);

        group.Select(docs[0].Id, SelectionModifier.Toggle);

        Assert.Empty(group.SelectedItemIds);
        Assert.Same(docs[0], group.ActiveItem);
        AssertInvariant(group);
    }

    [Fact]
    public void ExtendRange_SelectsFromAnchorToTarget()
    {
        var (group, docs) = GroupOf(5);
        group.Select(docs[1].Id);

        group.Select(docs[3].Id, SelectionModifier.ExtendRange);
        Assert.Equal(new HashSet<Guid> { docs[1].Id, docs[2].Id, docs[3].Id }, group.SelectedItemIds.ToHashSet());
        Assert.Same(docs[3], group.ActiveItem);

        // The anchor stays at docs[1]: extending backwards replaces the range.
        group.Select(docs[0].Id, SelectionModifier.ExtendRange);
        Assert.Equal(new HashSet<Guid> { docs[0].Id, docs[1].Id }, group.SelectedItemIds.ToHashSet());
        AssertInvariant(group);
    }

    [Fact]
    public void ExtendRange_AfterToggle_UsesToggledItemAsAnchor()
    {
        var (group, docs) = GroupOf(5);
        group.Select(docs[4].Id, SelectionModifier.Toggle);

        group.Select(docs[2].Id, SelectionModifier.ExtendRange);

        Assert.Equal(new HashSet<Guid> { docs[2].Id, docs[3].Id, docs[4].Id }, group.SelectedItemIds.ToHashSet());
    }

    [Fact]
    public void SelectAll_SelectsEverythingKeepsActiveAndRaisesOnce()
    {
        var (group, docs) = GroupOf(3);
        group.Select(docs[1].Id);
        var raised = 0;
        group.SelectionChanged += (_, _) => raised++;

        group.SelectAll();
        group.SelectAll();

        Assert.Equal(3, group.SelectedItemIds.Count);
        Assert.Same(docs[1], group.ActiveItem);
        Assert.Equal(1, raised);
        AssertInvariant(group);
    }

    [Fact]
    public void ClearSelection_EmptiesSelectionButKeepsActive()
    {
        var (group, docs) = GroupOf(3);
        group.SelectAll();
        var raised = 0;
        group.SelectionChanged += (_, _) => raised++;

        group.ClearSelection();
        group.ClearSelection();

        Assert.Empty(group.SelectedItemIds);
        Assert.Same(docs[0], group.ActiveItem);
        Assert.Equal(1, raised);
        AssertInvariant(group);
    }

    [Fact]
    public void ReselectingSameSingleItem_DoesNotRaiseSelectionChanged()
    {
        var (group, docs) = GroupOf(2);
        var raised = 0;
        group.SelectionChanged += (_, _) => raised++;

        group.Select(docs[0].Id);

        Assert.Equal(0, raised);
    }

    [Fact]
    public void RemovingActiveItem_ActivatesNeighbourAtSameIndex()
    {
        var (group, docs) = GroupOf(3);
        group.Select(docs[1].Id);

        Assert.True(group.Remove(docs[1].Id));

        Assert.Same(docs[2], group.ActiveItem);
        Assert.Equal([docs[2].Id], group.SelectedItemIds);
        AssertInvariant(group);
    }

    [Fact]
    public void RemovingLastActiveItem_ActivatesPreviousItem()
    {
        var (group, docs) = GroupOf(3);
        group.Select(docs[2].Id);

        group.Remove(docs[2].Id);

        Assert.Same(docs[1], group.ActiveItem);
        AssertInvariant(group);
    }

    [Fact]
    public void RemovingActiveItemOfMultiSelection_ActivatesNearestSelected()
    {
        var (group, docs) = GroupOf(5);
        group.Select(docs[0].Id);
        group.Select(docs[3].Id, SelectionModifier.Toggle);
        group.Select(docs[1].Id, SelectionModifier.Toggle);

        group.Remove(docs[1].Id);

        // After removal docs[3] sits at index 2 (distance 1 after), docs[0] at index 0 (distance 1 before).
        Assert.Same(docs[3], group.ActiveItem);
        Assert.Equal(new HashSet<Guid> { docs[0].Id, docs[3].Id }, group.SelectedItemIds.ToHashSet());
        AssertInvariant(group);
    }

    [Fact]
    public void RemovingActiveItemWhenSelectionEmpty_SelectsTheNeighbour()
    {
        var (group, docs) = GroupOf(3);
        group.ClearSelection();

        group.Remove(docs[0].Id);

        Assert.Same(docs[1], group.ActiveItem);
        Assert.Equal([docs[1].Id], group.SelectedItemIds);
        AssertInvariant(group);
    }

    [Fact]
    public void RemovingNonActiveSelectedItem_DropsItFromSelection()
    {
        var (group, docs) = GroupOf(3);
        group.SelectAll();
        var raised = 0;
        group.SelectionChanged += (_, _) => raised++;

        group.Remove(docs[2].Id);

        Assert.Same(docs[0], group.ActiveItem);
        Assert.Equal(new HashSet<Guid> { docs[0].Id, docs[1].Id }, group.SelectedItemIds.ToHashSet());
        Assert.Equal(1, raised);
    }

    [Fact]
    public void RemovingEverything_ClearsActiveAndSelection()
    {
        var (group, docs) = GroupOf(2);
        group.SelectAll();

        group.Remove(docs[0].Id);
        group.Remove(docs[1].Id);

        AssertInvariant(group);
        Assert.False(group.Remove(docs[0].Id));
    }

    [Fact]
    public void DirectCollectionRemoval_KeepsInvariant()
    {
        var (group, docs) = GroupOf(3);
        group.Select(docs[1].Id);

        group.Items.RemoveAt(1);

        Assert.Same(docs[2], group.ActiveItem);
        AssertInvariant(group);
    }

    [Fact]
    public void Move_ReordersAndKeepsSelection()
    {
        var (group, docs) = GroupOf(3);
        group.Select(docs[0].Id);

        group.Move(0, 2);

        Assert.Equal([docs[1], docs[2], docs[0]], group.Items);
        Assert.Same(docs[0], group.ActiveItem);
        Assert.Equal([docs[0].Id], group.SelectedItemIds);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 3)]
    [InlineData(3, 0)]
    public void Move_WithInvalidIndex_Throws(int from, int to)
    {
        var (group, _) = GroupOf(3);

        Assert.Throws<ArgumentOutOfRangeException>(() => group.Move(from, to));
    }

    [Fact]
    public void SelectOrActivateUnknownDocument_Throws()
    {
        var (group, _) = GroupOf(2);

        Assert.Throws<ArgumentException>(() => group.Select(Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => group.Activate(Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => group.ActiveItemId = Guid.NewGuid());
    }

    [Fact]
    public void Activate_SelectedItemKeepsMultiSelection()
    {
        var (group, docs) = GroupOf(3);
        group.SelectAll();

        group.Activate(docs[2].Id);

        Assert.Same(docs[2], group.ActiveItem);
        Assert.Equal(3, group.SelectedItemIds.Count);
    }

    [Fact]
    public void ActiveItemIdSetter_ToUnselectedItemReplacesSelection()
    {
        var (group, docs) = GroupOf(3);
        group.Select(docs[1].Id, SelectionModifier.Toggle);

        group.ActiveItemId = docs[2].Id;

        Assert.Equal([docs[2].Id], group.SelectedItemIds);
        Assert.Same(docs[2], group.ActiveItem);
    }

    [Fact]
    public void ActiveItemIdSetter_NullClearsActiveAndSelection()
    {
        var (group, _) = GroupOf(2);

        group.ActiveItemId = null;

        Assert.Null(group.ActiveItem);
        Assert.Empty(group.SelectedItemIds);
    }

    [Fact]
    public void ActiveItemChange_RaisesPropertyChangedForIdAndItem()
    {
        var (group, docs) = GroupOf(2);
        var changed = new List<string?>();
        ((INotifyPropertyChanged)group).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        group.Select(docs[1].Id);

        Assert.Contains(nameof(DocumentGroup.ActiveItemId), changed);
        Assert.Contains(nameof(DocumentGroup.ActiveItem), changed);
    }

    [Fact]
    public void SelectedItemIds_IsReadOnlyView()
    {
        var (group, docs) = GroupOf(2);

        var set = Assert.IsAssignableFrom<ISet<Guid>>(group.SelectedItemIds);
        Assert.Throws<NotSupportedException>(() => set.Add(docs[1].Id));
    }

    [Fact]
    public void Find_ReturnsDocumentOrNull()
    {
        var (group, docs) = GroupOf(2);

        Assert.Same(docs[1], group.Find(docs[1].Id));
        Assert.Null(group.Find(Guid.NewGuid()));
        Assert.Equal(-1, group.IndexOf(Guid.NewGuid()));
    }
}
