using System.ComponentModel;
using PreviewClone.Core;

namespace PreviewClone.Core.Tests;

public sealed class ObservableModelTests
{
    private sealed class Sample : ObservableModel
    {
        private int _value;

        public int Value
        {
            get => _value;
            set => SetProperty(ref _value, value);
        }
    }

    [Fact]
    public void SetProperty_RaisesOnlyWhenValueChanges()
    {
        var sample = new Sample();
        var raised = new List<string?>();
        ((INotifyPropertyChanged)sample).PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        sample.Value = 1;
        sample.Value = 1;
        sample.Value = 2;

        Assert.Equal(new[] { "Value", "Value" }, raised);
    }
}
