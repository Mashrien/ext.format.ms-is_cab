# Microsoft and InstallShield cabinets for MNXArchiver

`ext.format.ms-is_cab.mnxp` opens Microsoft and InstallShield cabinets in MNXArchiver. Browse the catalogue, preview a file, extract a selection, or add, replace and delete members in an editable cabinet. Opening uses the first four bytes: `MSCF` selects the Microsoft reader and `ISc(` selects InstallShield.

## Install

Download **one .mnxp** for [Linux x64 or Windows x64](https://github.com/Mashrien/ext.format.ms-is_cab/releases). Open **Help → Open Plugins Dir** in MNXArchiver, copy the download there as `ext.format.ms-is_cab.mnxp`, then restart. **Help → About** will show **Microsoft / InstallShield Cabinet**. Use MNXArchiver 2.1.3 or newer in the 2.1 series. The plugin includes its runtime and codecs.

## Create a cabinet

In MNXArchiver choose **Create Microsoft / InstallShield Cabinet**, select source files or folders, and name the output:

| New filename | Format written |
| --- | --- |
| `backup.cab` | Microsoft CAB 1.3, MSZIP compression |
| `backup.is.cab`, `backup.iscab` or `data1.cab` | InstallShield, one volume with an embedded index, Unicode names and a standard file group |

The naming convention only selects the writer at creation. An existing Microsoft cabinet named `data1.cab` still opens as Microsoft. New InstallShield archives are self-contained. To open one with the separate **unshield** command-line tool, name it `data1.cab` or another numbered volume name that tool recognizes.

## Editing existing cabinets

- **Microsoft** reads uncompressed, MSZIP, Quantum and LZX data. Editing rewrites an unsigned single cabinet with MSZIP. File order, DOS times and file attributes are retained for unchanged entries. CAB stores directory names as part of file paths. An empty directory cannot be added. Spanned Microsoft sets are unsupported. Cabinets with reserved headers or trailing data can be read and extracted, with rewriting disabled.
- **InstallShield** reads the classic v0/v5 and v6-style layouts, including later UTF-16 names, framed or legacy DEFLATE where applicable, and stored data. Keep numbered volumes and the original `.hdr` together and open the first `.cab`. New cabinets support adding, replacing and deleting entries, including directories.
- In existing modern single-volume InstallShield sets with one file group covering the entire index, adding extends the group and deleting marks slots inactive. The editor preserves existing slot numbers, file records and component references. In more complex sets, eligible ordinary members can still be replaced without rebuilding installer groups. Linked, split and legacy entries are available for reading where supported. Duplicate folder/file paths across installer groups cannot be represented by the MNX ABI.
- Updates use sibling staging files. For a separate InstallShield header, the data volume is published first and retains the old payloads until the header switches. Allow space for a second copy. Replacing or deleting a file in a third-party installer does not update an external MSI database, catalogue signature, or setup script.

## Build

Requires the .NET 10 SDK and CMake. Linux needs Clang, a system linker and the NativeAOT development prerequisites. Windows needs the Visual Studio x64 C++ build tools, CMake and Windows SDK.

```sh
./build.sh linux-x64
```

```powershell
./build.ps1 win-x64
```

The default output is `../MNX_Builds/ext.format.ms-is_cab/<runtime>/ext.format.ms-is_cab.mnxp`. Both scripts accept an output directory as the second argument.

`Microsoft/` contains the CAB catalogue, writer and folder streaming code. `InstallShield/` handles volumes, directory tables, file records and installer-preserving edits. `Native/` contains the statically linked libmspack decoders. `NativeExports.cs` exposes MNX plugin ABI 1.

To run the basic create/list/extract/add/replace/delete check, pass the built module to `python tests/basic_io.py /path/to/ext.format.ms-is_cab.mnxp`. The test creates its inputs in a temporary directory.

[Microsoft cabinet specification](https://download.microsoft.com/download/4/D/A/4DA14F27-B4EF-4170-A6E6-5B1EF85B1BAA/%5BMS-CAB%5D.pdf) · [Revenera cabinet overview](https://docs.revenera.com/installshield26helplib/helplibrary/IsCabViewOverview.htm) · [Source credits](THIRD-PARTY.txt) · [GPL-3.0-only](LICENSE)
