# File Lab

**Try to make it lose a file.**

![File Lab's start page: Can you make File Lab lose a file?](images/start.png)

File Lab is a file engine for Windows with a deliberately plain window on top. It copies, moves, renames, deletes, zips, unzips, and undoes all of that. It is an experiment: how careful can a Windows file engine be with your files? The code is here so that other people can read it and try to break it.

The window works like a bare File Explorer: folders on the left, files on the right, right-click, drag and drop, the usual shortcuts. It is plain on purpose. The interesting part is `src/FileLab.Engine`.

## Is it safe to run?

It is test software, so use files you don't mind losing. It is also fenced in:

- It only changes files inside **test folders it has made itself**, on your Desktop. Choose a folder of your own and it makes a copy there and works on that: your folder is read, never changed. It checks where a folder really is, so a link inside doesn't lead out of it.
- It is still test software, so keep a backup of anything that matters.
- It never goes online by itself, sends nothing, doesn't update itself and never asks for an administrator.
- It never empties the Recycle Bin. Deleted test files do go into your Recycle Bin, and "Check nothing is lost" reads the ones that came from the folders you have open in it.
- If your Desktop is kept in a cloud (OneDrive does this), the test folder is synced like anything else there.

If you find a way around the fence, that is a bug we want to hear about.

## Run it

You need 64-bit Windows 10 or 11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```
dotnet run --project src/FileLab
```

Run the tests:

```
dotnet test tests/FileLab.Tests
```

The tests work in your temporary folder. Some use the real Recycle Bin, with files they have just made, and take those out again afterwards.

## Five minutes of breaking things

1. **Create test files** makes a "File Lab Test" folder on your Desktop, full of awkward files, and remembers what each one holds (SHA-256). **Add harder files** adds names and paths Windows itself has trouble with. Explorer can't delete those, so delete them in File Lab.
2. Or **Copy my own folder...** makes a copy of a folder of yours on the Desktop, and remembers it in the same way.
3. Use it like File Explorer, and do your worst. Cancel halfway. Replace files, then undo. Change a file between Undo and Redo. Pull out the USB stick. End the program in Task Manager.
4. **Check nothing is lost** looks for the contents of every remembered file, wherever they are now, and for half-made files left behind.
5. **Copy log** (F12 shows it) and open an issue. The log leaves out your user folder and where the test folder is. File names inside it are shown, so read it before you post it.
6. When you close File Lab, it offers to delete the test files, or to show them in Explorer so you can. If there are harder files among them, it offers only to delete them itself.

### If a test folder won't go away

Start File Lab and choose the folder with **Copy my own folder...**. A test folder is opened, not copied. Then close File Lab and let it delete the folder.

If File Lab offers to copy it instead, its marker file is gone, because something deleted part of the folder. Put an empty file called `.this-is-a-file-lab-test-folder` in the folder and try again. Only do that in a folder File Lab made: everything in it will be deleted.

## What it promises

| | |
|---|---|
| **Move** | The original goes only once the copy has arrived whole. |
| **Replace** | The old file goes to the Recycle Bin first and comes back if the new one doesn't arrive. On a drive with no Recycle Bin, the new file arrives beside the old one before taking its place. |
| **Cancel** | A half-copied file never stands under the real name. |
| **Undo** | Never overwrites, and never removes something you have changed since. |
| **Delete** | Never for good without asking. |
| **Rename many** | All of them or none. |
| **Unzip** | Nothing lands outside the folder it is unpacked to, whatever the archive says. |
| **Links** | A folder link is copied, moved or deleted as a link. What it points to is left alone. |

Something that breaks one of these is the best report you can send.

## Known weak spots

- "The same file" is decided by size and date, not by reading both.
- If the power goes during a rename of many files, some can be left called `.filelab-rename-...`.
- Undo is kept in memory. It is gone when the program closes.
- An archive that lies about how big its contents are can fill the drive.
- A folder holding a name that ends in a dot or a space can't go to the Recycle Bin. File Lab asks, then deletes it for good. Such a file or folder picked by itself is still refused.
- Hidden streams on *files* are copied. Hidden streams on *folders* are not.

## Where to look

| File | What it does |
|---|---|
| `Jobs/FileJobs.Transfer.cs` | The steps of a copy or move, what happens when part of it fails, and its Undo |
| `Jobs/FileJobs.Delete.cs` | Deleting, and bringing things back |
| `FileSystem/FileCopier.cs` | The copying itself |
| `FileSystem/FileCopier.WriteOut.cs` | Making sure the copy is on the disk before the original goes |
| `FileSystem/TransferPlanner.cs` | Names already taken, and merging folders |
| `FileSystem/RecycleBin.cs` | Finding the right item in the Recycle Bin again |
| `Naming/BatchRenamer.cs` | Renaming many files, all or nothing |
| `Archives/ArchiveService.cs` | Zip, 7z and tar |
| `Checks/TestFolders.cs` | The fence |

## Reporting

Please open an issue with what you did, what you expected, what happened, the log, and the kind of drive (internal, USB, network, cloud). See [SECURITY.md](SECURITY.md) for anything that could be used to harm someone.

We are asking for reports, not code: pull requests can't be taken at the moment.

## Licence

You may read this code, and build and run it to test it. No other permission is given for now. The parts made by others keep their own licences: see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
