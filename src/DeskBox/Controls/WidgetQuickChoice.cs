namespace DeskBox.Controls;

/// <summary>Options retain their persisted values even when the displayed labels coincide.</summary>
internal sealed class WidgetQuickChoice<T>(
    (T Value, string Text)[] options, Func<T> read, Func<T, Task> write)
{
    internal int SelectedIndex
    {
        get
        {
            var selected = read();
            return Array.FindIndex(options, item => EqualityComparer<T>.Default.Equals(item.Value, selected));
        }
    }

    internal Task SelectAsync(int index)
    {
        if ((uint)index >= (uint)options.Length || SelectedIndex == index)
            return Task.CompletedTask;

        return write(options[index].Value);
    }
}
