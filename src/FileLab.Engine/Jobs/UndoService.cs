using FileLab.Engine.FileSystem;

namespace FileLab.Engine.Jobs;

/// <summary>One reversible file operation (rename, move, copy, new folder...).</summary>
public interface IUndoable
{
    string Description { get; }
    Task UndoAsync();
    Task RedoAsync();
}

/// <summary>Ctrl+Z / Ctrl+Y for file operations. Deletes go to the Recycle Bin and are restored from there by Windows.</summary>
public sealed class UndoService
{
    /// <summary>Steps kept. Enough for a spell of renaming and sorting; further back would change folders long out of sight.</summary>
    private const int Limit = 20;
    private readonly LinkedList<IUndoable> _undo = new();
    private readonly Stack<IUndoable> _redo = new();

    public event Action? Changed;

    public string? NextUndo => _undo.Last?.Value.Description;
    public string? NextRedo => _redo.Count > 0 ? _redo.Peek().Description : null;

    public void Push(IUndoable op)
    {
        _undo.AddLast(op);
        if (_undo.Count > Limit) _undo.RemoveFirst();
        _redo.Clear();
        _failed = null;
        for (var g = _current.Value; g is not null; g = g.Outer) g.Took(op);
        Changed?.Invoke();
    }

    /// <summary>The last step (compared, to see whether it's still the one to undo).</summary>
    public object? Mark => _undo.Last?.Value;

    private readonly AsyncLocal<Group?> _current = new();

    /// <summary>
    /// The steps pushed from here on by this very piece of work, and what it awaits — never those of something else done
    /// meanwhile: a rename made while a long move into a new folder ran became part of that move's step, or was forgotten
    /// with it.
    /// </summary>
    public Group Collect()
    {
        var group = new Group(this, _current.Value);
        _current.Value = group;
        return group;
    }

    public sealed class Group : IDisposable
    {
        private readonly UndoService _of;
        private readonly List<IUndoable> _steps = [];
        private bool _over;
        internal Group? Outer { get; }

        internal Group(UndoService of, Group? outer) => (_of, Outer) = (of, outer);

        internal void Took(IUndoable op) { if (!_over) _steps.Add(op); }

        /// <summary>The last step pushed by this work, or null.</summary>
        public object? Last => _steps.Count > 0 ? _steps[^1] : null;

        // Out of the list, oldest first. (One undone meanwhile isn't there any more, and stays out.)
        private List<IUndoable> Take() { _over = true; return [.. _steps.Where(_of._undo.Remove)]; }

        /// <summary>They become one (undone last-first, redone in order).</summary>
        public void Combine(string description)
        {
            var steps = Take();
            if (steps.Count == 0) return;
            var one = steps.Count == 1 ? steps[0] : new Combined(description, steps);
            _of._undo.AddLast(one);
            Outer?.Took(one);
            _of.Changed?.Invoke();
        }

        /// <summary>They're forgotten, not undone (they came to nothing).</summary>
        public void Drop()
        {
            Take();
            _of.Changed?.Invoke();
        }

        public void Dispose()
        {
            _over = true;
            if (ReferenceEquals(_of._current.Value, this)) _of._current.Value = Outer;
        }
    }

    /// <summary>Several steps as one. Stopped halfway (one failed), the next try goes on from there.</summary>
    private sealed class Combined(string description, List<IUndoable> steps) : IUndoable
    {
        private int _standing = steps.Count; // (how many of them are done, not undone)
        public string Description => description;
        public async Task UndoAsync() { for (; _standing > 0; _standing--) await steps[_standing - 1].UndoAsync(); }
        public async Task RedoAsync() { for (; _standing < steps.Count; _standing++) await steps[_standing].RedoAsync(); }
    }

    /// <summary>What couldn't be undone (or redone) the last time it was tried.</summary>
    private IUndoable? _failed;

    /// <summary>It failed. Once: it stays the next one, to try again. Twice running: it's let go, or it would stand in the way
    /// of every step before it for good. Cancelled by the user isn't failing.</summary>
    /// <returns>False: let go (what to throw then is in <paramref name="say"/>).</returns>
    private bool KeepAfter(Exception ex, IUndoable step, string next, out Exception? say)
    {
        say = null;
        if (ex is OperationCanceledException) { _failed = null; return true; }
        if (!ReferenceEquals(_failed, step)) { _failed = step; return true; }
        _failed = null;
        say = new IOException($"{ex.Message.TrimEnd('.')}. That was the second try, so {next} goes on to the one before it now", ex);
        return false;
    }

    /// <summary>An undo or redo is still going: another waits its turn (callers ignore the key meanwhile). Held-down Ctrl+Z
    /// repeats: each press started the next step while the last was still moving files.</summary>
    public bool IsBusy { get; private set; }

    /// <summary>What the step now being undone or redone has to say instead of "Undid: …" (part of it couldn't be done, the
    /// Recycle Bin was emptied). It used to say "Undid" whatever came of it.</summary>
    public string? Note { get; private set; }
    private bool _cameToNothing;

    /// <param name="nothing">Nothing was done, and trying again won't change that (what it was about is gone): the step is
    /// dropped, not kept as the next one — it would stand in the way of every step before it.</param>
    public void Say(string note, bool nothing = false)
    {
        Note = note;
        _cameToNothing |= nothing;
    }

    public async Task<string?> UndoAsync()
    {
        if (IsBusy || _undo.Last is not { } node) return null;
        IsBusy = true;
        (Note, _cameToNothing) = (null, false);
        using var working = FileWork.Begin("Undoing", steps: true);
        _undo.RemoveLast();
        try { await node.Value.UndoAsync(); _failed = null; }
        catch (Exception ex)
        {
            // Not undone: it stays the next thing to undo (it used to vanish from both lists).
            bool keep = KeepAfter(ex, node.Value, "Undo", out var say);
            if (keep) _undo.AddLast(node.Value);
            Changed?.Invoke();
            if (keep) throw;
            throw say!;
        }
        finally { IsBusy = false; }
        if (!_cameToNothing) _redo.Push(node.Value);
        Changed?.Invoke();
        return node.Value.Description;
    }

    public async Task<string?> RedoAsync()
    {
        if (IsBusy || _redo.Count == 0) return null;
        IsBusy = true;
        (Note, _cameToNothing) = (null, false);
        using var working = FileWork.Begin("Doing again", steps: true);
        var op = _redo.Pop();
        try { await op.RedoAsync(); _failed = null; }
        catch (Exception ex)
        {
            bool keep = KeepAfter(ex, op, "Redo", out var say);
            if (keep) _redo.Push(op); // (not redone: still the next to redo)
            Changed?.Invoke();
            if (keep) throw;
            throw say!;
        }
        finally { IsBusy = false; }
        if (!_cameToNothing) _undo.AddLast(op);
        Changed?.Invoke();
        return op.Description;
    }
}

/// <summary>A simple undoable built from two delegates.</summary>
public sealed class DelegateUndoable(string description, Func<Task> undo, Func<Task> redo) : IUndoable
{
    public string Description => description;
    public Task UndoAsync() => undo();
    public Task RedoAsync() => redo();
}
