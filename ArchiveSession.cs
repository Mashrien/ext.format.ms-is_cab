namespace Mnx.Cabinets;

internal enum ArchiveKind { Microsoft, InstallShield }

internal sealed class ArchiveSession : IDisposable {
    internal FileStream File { get; }
    internal ArchiveKind Kind { get; }
    internal ArchiveView View { get; }
    internal Dictionary<string, Member> Index { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> BackingFiles { get; } = new(ArchivePaths.DiskComparer);
    internal string? StagedHeader { get; }
    internal InstallShieldCatalog? EditableCatalog { get; set; }
    internal Dictionary<string, InstallShieldLocation> Replacements { get; } = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _owned = new();

    internal ArchiveSession(string path, Action check, string? stagedHeader = null) {
        StagedHeader = stagedHeader;
        File = OpenBacking(path);
        try {
            Span<byte> signature = stackalloc byte[4];
            File.ReadExactly(signature);
            File.Position = 0;
            if (signature.SequenceEqual("MSCF"u8)) {
                Kind = ArchiveKind.Microsoft;
                View = MicrosoftCabinet.Open(this, check);
                }
            else if (signature.SequenceEqual("ISc("u8)) {
                Kind = ArchiveKind.InstallShield;
                View = InstallShieldCabinet.Open(this, path, check);
                }
            else {
                throw new InvalidDataException("Expected a Microsoft (MSCF) or InstallShield (ISc() cabinet.");
                }
            foreach (Member member in View.Members) {
                check();
                string name = ArchivePaths.Entry(member.Path);
                if (member.Path != name || !Index.TryAdd(name, member)) {
                    throw new InvalidDataException("Invalid or duplicate cabinet path: " + name);
                    }
                }
            foreach (Member member in View.Members) {
                int slash = member.Path.LastIndexOf('/');
                while (slash > 0) {
                    string parent = member.Path[..slash];
                    if (Index.TryGetValue(parent, out Member? existing)) {
                        if (!existing.IsDirectory) {
                            throw new InvalidDataException("A file occupies a directory: " + parent);
                            }
                        break;
                        }
                    Index.Add(parent, new Member(parent, 0, () => Stream.Null, true));
                    if (Index.Count > PluginProtocol.MaxEntries) {
                        throw new InvalidDataException("Too many cabinet entries.");
                        }
                    slash = parent.LastIndexOf('/');
                    }
                }
            }
        catch {
            Dispose();
            throw;
            }
        }

    internal FileStream OpenBacking(string path) {
        ArchivePaths.CheckFile(path);
        FileStream stream = ArchiveInput.OpenRead(new FileInfo(path));
        _owned.Add(stream);
        BackingFiles.Add(path);
        return stream;
        }

    internal bool IsBackingFile(string path) => BackingFiles.Contains(path) ||
        (Kind == ArchiveKind.InstallShield && InstallShieldCabinet.IsCompanion(File.Name, path));

    internal void Own(IDisposable item) => _owned.Add(item);

    internal Member Find(string? path) {
        string name = ArchivePaths.Entry(path);
        if (Index.TryGetValue(name, out Member? member)) {
            return member;
            }
        throw new FileNotFoundException("Cabinet member does not exist: " + name);
        }

    internal PluginResponse Listing() => new PluginResponse {
        ArchiveVersion = Kind == ArchiveKind.Microsoft ? "1.3" : "6.0",
        AvailableActions = View.CanRewrite ? NativeExports.AllActions : NativeExports.ReadActions
            | (Replacements.Count > 0 ? PluginActions.Replace : PluginActions.None)
            | (EditableCatalog != null ? PluginActions.Add | PluginActions.Delete : PluginActions.None),
        Entries = Index.Values.Select(member => new PluginEntry(member.Path, member.Length, member.IsDirectory)).ToArray()
        };

    public void Dispose() {
        for (int i = _owned.Count - 1; i >= 0; i--) {
            _owned[i].Dispose();
            }
        _owned.Clear();
        }
    }
