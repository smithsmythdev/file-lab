# Made by others

File Lab uses these. They are fetched as packages when it is built; none of their code is in this folder.

| | Licence | Where from |
|---|---|---|
| **7-Zip** (`7z.dll`, by Igor Pavlov), in the package 7z.Libs 26.6.0 (by Denis Kuzmin) | GNU LGPL, with BSD parts and the unRAR restriction. The package itself: MIT | https://www.7-zip.org, https://github.com/3F/7z.Libs |
| **SevenZipSharp** (Squid-Box.SevenZipSharp 1.6.2.24) | GNU LGPL 3.0 | https://github.com/squid-box/SevenZipSharp |
| **xUnit** and **Microsoft.NET.Test.Sdk** (tests only) | Apache 2.0, MIT | https://xunit.net, https://github.com/microsoft/vstest |

- The full licence texts are in [licenses](licenses).
- `7z.dll` and `SevenZipSharp.dll` are separate files beside the program. You can replace either with your own build.
- The unRAR code in 7-Zip may not be used to recreate the RAR compression method. File Lab opens RAR archives and never makes them.
