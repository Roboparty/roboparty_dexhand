using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Xml.Linq;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using YamlDotNet.RepresentationModel;

namespace RpHand.Core.Services;

public static class ResourceLoader
{
    static ResourceLoader()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static string GetAssetsDir()
    {
        string baseDir = AppContext.BaseDirectory;
        string cwd = Directory.GetCurrentDirectory();
        string[] candidates =
        [
            Path.Combine(baseDir, "assets"),
            Path.Combine(cwd, "assets"),
            Path.Combine(cwd, "host", "assets"),
            Path.Combine(cwd, "rphand_host_avalonia", "assets"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "assets")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "assets")),
        ];
        foreach (string c in candidates)
        {
            if (Directory.Exists(c))
                return c;
        }
        return candidates[0];
    }

    public static string? GetAppIconPath(string? assetsDir = null)
    {
        string path = Path.Combine(assetsDir ?? GetAssetsDir(), "rphand.ico");
        return File.Exists(path) ? path : null;
    }

    public static string ReadTextAuto(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        // UTF-8 BOM
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
            return Encoding.UTF8.GetString(raw, 3, raw.Length - 3);

        // Try strict UTF-8
        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return strictUtf8.GetString(raw);
        }
        catch (DecoderFallbackException)
        {
        }

        // Fall back to GB18030
        try
        {
            return Encoding.GetEncoding("GB18030").GetString(raw);
        }
        catch
        {
            return Encoding.UTF8.GetString(raw);
        }
    }

    private static int ParseHexOrInt(string? val, int defaultVal = 0)
    {
        string s = (val ?? string.Empty).Trim();
        if (s.Length == 0)
            return defaultVal;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return int.TryParse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hx)
                ? hx
                : defaultVal;
        }
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv)
            ? iv
            : defaultVal;
    }

    /// <summary>
    /// RFC 4180 CSV parser supporting quoted fields with embedded commas, quotes, and newlines.
    /// </summary>
    public static List<Dictionary<string, string>> ParseCsvWithHeader(string text)
    {
        var rows = new List<List<string>>();
        var currentRow = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
            }
            else
            {
                if (c == '"' && field.Length == 0)
                {
                    inQuotes = true;
                }
                else if (c == ',')
                {
                    currentRow.Add(field.ToString());
                    field.Clear();
                }
                else if (c == '\r' || c == '\n')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                        i++;
                    currentRow.Add(field.ToString());
                    field.Clear();
                    if (currentRow.Count > 1 || (currentRow.Count == 1 && currentRow[0].Length > 0))
                        rows.Add(currentRow);
                    currentRow = new List<string>();
                }
                else
                {
                    field.Append(c);
                }
            }
        }

        if (field.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(field.ToString());
            if (currentRow.Count > 1 || (currentRow.Count == 1 && currentRow[0].Length > 0))
                rows.Add(currentRow);
        }

        var result = new List<Dictionary<string, string>>();
        if (rows.Count < 2)
            return result;

        List<string> header = rows[0];
        for (int r = 1; r < rows.Count; r++)
        {
            List<string> cols = rows[r];
            var dict = new Dictionary<string, string>(header.Count, StringComparer.Ordinal);
            for (int c = 0; c < header.Count; c++)
            {
                string key = header[c];
                if (string.IsNullOrEmpty(key)) continue;
                dict[key] = c < cols.Count ? cols[c] : string.Empty;
            }
            result.Add(dict);
        }
        return result;
    }

    public static Dictionary<(int GroupIndex, int GroupSubIndex), SdoAddressEntry> LoadSdoAddressMap(string? assetsDir = null)
    {
        string baseDir = assetsDir ?? GetAssetsDir();
        string csvPath = Path.Combine(baseDir, "config_params_sdo_address.csv");
        var result = new Dictionary<(int, int), SdoAddressEntry>();
        if (!File.Exists(csvPath))
            return result;

        string text = ReadTextAuto(csvPath);
        foreach (var row in ParseCsvWithHeader(text))
        {
            row.TryGetValue("GroupIndex", out var giRaw);
            row.TryGetValue("GroupSubIndex", out var gsRaw);
            int gi = ParseHexOrInt(giRaw, -1);
            int gs = ParseHexOrInt(gsRaw, -1);
            if (gi < 0 || gs < 0)
                continue;

            int[] indices = new int[HandConstants.NumAxes];
            for (int i = 0; i < HandConstants.NumAxes; i++)
            {
                row.TryGetValue($"Index(轴{i + 1})", out var idxRaw);
                indices[i] = ParseHexOrInt(idxRaw, 0);
            }

            row.TryGetValue("SubIndex", out var subRaw);
            row.TryGetValue("ParaName", out var paraName);
            row.TryGetValue("Modbus地址", out var modbusAddr);
            row.TryGetValue("DecPlaces", out var decRaw);
            row.TryGetValue("Units", out var units);

            result[(gi, gs)] = new SdoAddressEntry(
                GroupIndex: gi,
                GroupSubIndex: gs,
                ParaName: (paraName ?? string.Empty).Trim(),
                AxisIndices: indices,
                SubIndex: ParseHexOrInt(subRaw, 0),
                ModbusAddr: (modbusAddr ?? string.Empty).Trim(),
                DecPlaces: ParseHexOrInt(decRaw, 0),
                Units: (units ?? string.Empty).Trim());
        }
        return result;
    }

    public static List<Dh116sParam> LoadDh116sParams(string? assetsDir = null)
    {
        string baseDir = assetsDir ?? GetAssetsDir();
        string csvPath = Path.Combine(baseDir, "config_params_DH116S.csv");
        var list = new List<Dh116sParam>();
        if (!File.Exists(csvPath))
            return list;

        var sdoMap = LoadSdoAddressMap(baseDir);
        string text = ReadTextAuto(csvPath);

        static string Get(Dictionary<string, string> r, string k, string def = "")
            => r.TryGetValue(k, out var v) ? v.Trim() : def;

        foreach (var row in ParseCsvWithHeader(text))
        {
            int gi = ParseHexOrInt(Get(row, "group_index"), 0);
            int gs = ParseHexOrInt(Get(row, "group_subindex"), 0);
            sdoMap.TryGetValue((gi, gs), out var sdoEntry);

            string[] axisVals = new string[HandConstants.NumAxes];
            for (int i = 0; i < HandConstants.NumAxes; i++)
                axisVals[i] = Get(row, $"axis_{i + 1}");

            list.Add(new Dh116sParam
            {
                RowId = ParseHexOrInt(Get(row, "id"), list.Count + 1),
                GroupName = Get(row, "group_name"),
                ParamName = Get(row, "param_name"),
                Address = Get(row, "address"),
                DataAttr = Get(row, "data_attr", "uint16"),
                AxisDefaults = axisVals,
                MinValue = Get(row, "min_value"),
                MaxValue = Get(row, "max_value"),
                DefaultValue = Get(row, "default_value"),
                DecPlaces = ParseHexOrInt(Get(row, "dec_places"), 0),
                Unit = Get(row, "unit"),
                Access = Get(row, "access", "RW"),
                Description = Get(row, "description"),
                GroupIndex = gi,
                GroupSubIndex = gs,
                SdoAxisIndices = sdoEntry is not null ? [.. sdoEntry.AxisIndices] : [],
                SdoSubIndex = sdoEntry?.SubIndex ?? 0,
                CurrentValues = (string[])axisVals.Clone(),
            });
        }
        return list;
    }

    public static List<PresetGesture> LoadPresetGestures(string? assetsDir = null)
    {
        string baseDir = assetsDir ?? GetAssetsDir();
        string yamlPath = Path.Combine(baseDir, "yaml_preset_gestures.yaml");
        var gestures = new List<PresetGesture>();
        if (!File.Exists(yamlPath))
            return gestures;

        var yaml = new YamlStream();
        using (var reader = new StringReader(ReadTextAuto(yamlPath)))
            yaml.Load(reader);

        if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is not YamlMappingNode root)
            return gestures;

        if (!root.Children.TryGetValue(new YamlScalarNode("gestures"), out var gNode) ||
            gNode is not YamlSequenceNode gSeq)
            return gestures;

        foreach (YamlNode itemNode in gSeq)
        {
            if (itemNode is not YamlMappingNode item)
                continue;

            int gid = ReadYamlInt(item, "id", gestures.Count + 1);
            var (defaultName, defaultDesc) = HandConstants.PresetGestureMeta.TryGetValue(gid, out var meta)
                ? meta
                : ($"手势 {gid}", "自定义预设手势");

            var actions = new List<GestureAction>();
            if (item.Children.TryGetValue(new YamlScalarNode("actions"), out var actNode) &&
                actNode is YamlSequenceNode actSeq)
            {
                foreach (YamlNode aNode in actSeq)
                {
                    if (aNode is not YamlMappingNode act)
                        continue;

                    string actType = ReadYamlString(act, "type", "movement");
                    int[] ids = ReadYamlIntArray(act, "ids", [1, 2, 3, 4, 5, 6]);
                    int[] pos = ReadYamlRoundedIntArray(act, "angles", [0, 0, 0, 0, 0, 0]);
                    int[] vels = ReadYamlRoundedIntArray(act, "velocitys", [20000, 20000, 20000, 20000, 20000, 20000]);
                    int[] curs = ReadYamlRoundedIntArray(act, "currents", [1000, 1000, 1000, 1000, 1000, 1000]);
                    int delay = ReadYamlInt(act, "delay_ms", 550);

                    actions.Add(new GestureAction(actType, ids, pos, vels, curs, delay));
                }
            }

            gestures.Add(new PresetGesture(gid, defaultName, defaultDesc, actions));
        }

        return gestures;
    }

    // ------------------------------------------------------------------
    // URDF Model Loader, STL Mesh Loader & Exact Kinematics
    // ------------------------------------------------------------------
    private static Vector3 ParseVec3(string? raw, Vector3 defaultVal)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return defaultVal;
        string[] parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
            return defaultVal;
        return new Vector3(
            float.Parse(parts[0], CultureInfo.InvariantCulture),
            float.Parse(parts[1], CultureInfo.InvariantCulture),
            float.Parse(parts[2], CultureInfo.InvariantCulture));
    }

    private static Vector3 HexToRgb(string hex)
    {
        string s = hex.TrimStart('#');
        if (s.Length == 6 &&
            int.TryParse(s[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r) &&
            int.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g) &&
            int.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b))
        {
            return new Vector3(r / 255f, g / 255f, b / 255f);
        }
        return new Vector3(0.898f, 0.918f, 0.929f);
    }

    private static string ResolveUrdfMeshPath(string urdfDir, string filename)
    {
        string raw = (filename ?? string.Empty).Trim();
        if (raw.StartsWith("package://", StringComparison.Ordinal))
        {
            string rem = raw["package://".Length..];
            int slash = rem.IndexOf('/');
            string rel = slash >= 0 ? rem[(slash + 1)..] : rem;
            rel = rel.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string? p1 = Directory.GetParent(urdfDir)?.FullName;
            string? p2 = p1 is not null ? Directory.GetParent(p1)?.FullName : null;
            foreach (string? b in new[] { urdfDir, p1, p2 })
            {
                if (b is null) continue;
                string cand = Path.Combine(b, rel);
                if (File.Exists(cand))
                    return cand;
            }
            return Path.Combine(urdfDir, rel);
        }
        if (raw.StartsWith("file://", StringComparison.Ordinal))
            return raw["file://".Length..];
        return Path.IsPathRooted(raw) ? raw : Path.Combine(urdfDir, raw.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar));
    }

    private static YamlMappingNode? LoadUrdfMeta(string urdfRoot, string handModel)
    {
        string[] metaPaths =
        [
            Path.Combine(urdfRoot, handModel, "model_meta.yaml"),
            Path.Combine(urdfRoot, "model_meta.yaml"),
        ];
        foreach (string mp in metaPaths)
        {
            if (!File.Exists(mp))
                continue;
            var yaml = new YamlStream();
            using var reader = new StringReader(ReadTextAuto(mp));
            yaml.Load(reader);
            if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is not YamlMappingNode root)
                continue;
            if (!root.Children.TryGetValue(new YamlScalarNode("models"), out var modelsNode) ||
                modelsNode is not YamlMappingNode models)
                continue;

            if (models.Children.TryGetValue(new YamlScalarNode(handModel), out var m1) && m1 is YamlMappingNode map1)
                return map1;
            if (models.Children.TryGetValue(new YamlScalarNode("DH116S"), out var m2) && m2 is YamlMappingNode map2)
                return map2;
        }
        return null;
    }

    public static string? ResolveUrdfPath(
        string handModel = "DH116S",
        string direction = "Right",
        string? assetsDir = null)
    {
        string baseDir = assetsDir ?? GetAssetsDir();
        string urdfRoot = Path.Combine(baseDir, "urdf");
        string side = string.Equals(direction.Trim(), "left", StringComparison.OrdinalIgnoreCase) ? "left" : "right";
        var meta = LoadUrdfMeta(urdfRoot, handModel);

        var candidates = new List<string>();
        if (meta is not null &&
            meta.Children.TryGetValue(new YamlScalarNode(side), out var sNode) &&
            sNode is YamlMappingNode sideCfg)
        {
            string rel = ReadYamlString(sideCfg, "urdf", "");
            if (!string.IsNullOrEmpty(rel))
            {
                string norm = rel.Replace('/', Path.DirectorySeparatorChar);
                candidates.Add(Path.Combine(urdfRoot, handModel, norm));
                candidates.Add(Path.Combine(urdfRoot, norm));
            }
        }
        candidates.Add(Path.Combine(urdfRoot, handModel, side, "hand.urdf"));
        candidates.Add(Path.Combine(urdfRoot, side, "hand.urdf"));
        candidates.Add(Path.Combine(urdfRoot, "right", "hand.urdf"));

        foreach (string p in candidates)
        {
            if (File.Exists(p))
                return p;
        }
        return null;
    }

    public static List<string> ListRegisteredUrdfModels(string? assetsDir = null)
    {
        string baseDir = assetsDir ?? GetAssetsDir();
        string urdfRoot = Path.Combine(baseDir, "urdf");
        var found = new List<string>();
        string metaPath = Path.Combine(urdfRoot, "model_meta.yaml");
        if (File.Exists(metaPath))
        {
            var yaml = new YamlStream();
            using var reader = new StringReader(ReadTextAuto(metaPath));
            yaml.Load(reader);
            if (yaml.Documents.Count > 0 &&
                yaml.Documents[0].RootNode is YamlMappingNode root &&
                root.Children.TryGetValue(new YamlScalarNode("models"), out var modelsNode) &&
                modelsNode is YamlMappingNode models)
            {
                foreach (var kv in models.Children)
                {
                    if (kv.Key is YamlScalarNode sc && !string.IsNullOrEmpty(sc.Value))
                        found.Add(sc.Value);
                }
            }
        }
        if (Directory.Exists(urdfRoot))
        {
            foreach (string sub in Directory.GetDirectories(urdfRoot).OrderBy(x => x, StringComparer.Ordinal))
            {
                string name = Path.GetFileName(sub);
                string low = name.ToLowerInvariant();
                if (low is "left" or "right" or "meshes")
                    continue;
                if (File.Exists(Path.Combine(sub, "right", "hand.urdf")) ||
                    File.Exists(Path.Combine(sub, "left", "hand.urdf")))
                {
                    if (!found.Contains(name))
                        found.Add(name);
                }
            }
        }
        return found.Count > 0 ? found : ["DH116S"];
    }

    public static UrdfModel LoadUrdfModel(
        string handModel = "DH116S",
        string direction = "Right",
        string? urdfPath = null,
        string? assetsDir = null)
    {
        string baseDir = assetsDir ?? GetAssetsDir();
        string urdfRoot = Path.Combine(baseDir, "urdf");
        string side = string.Equals(direction.Trim(), "left", StringComparison.OrdinalIgnoreCase) ? "left" : "right";
        var meta = LoadUrdfMeta(urdfRoot, handModel);

        string? resolved = urdfPath is not null ? Path.GetFullPath(urdfPath) : ResolveUrdfPath(handModel, direction, baseDir);
        if (resolved is null || !File.Exists(resolved))
            throw new FileNotFoundException($"URDF not found for model={handModel}, side={side}", resolved);

        string defaultShellHex = meta is not null ? ReadYamlString(meta, "default_shell_color", "#E5EAED") : "#E5EAED";
        Vector3 shellRgb = HexToRgb(defaultShellHex);

        YamlMappingNode? sideCfg = null;
        if (meta is not null &&
            meta.Children.TryGetValue(new YamlScalarNode(side), out var sNode) &&
            sNode is YamlMappingNode sMap)
        {
            sideCfg = sMap;
        }

        Vector3 rootRot = Vector3.Zero;
        if (urdfPath is null && sideCfg is not null &&
            sideCfg.Children.TryGetValue(new YamlScalarNode("root_rotation_deg"), out var rotNode) &&
            rotNode is YamlSequenceNode rotSeq && rotSeq.Children.Count >= 3)
        {
            rootRot = new Vector3(
                float.Parse(((YamlScalarNode)rotSeq.Children[0]).Value ?? "0", CultureInfo.InvariantCulture),
                float.Parse(((YamlScalarNode)rotSeq.Children[1]).Value ?? "0", CultureInfo.InvariantCulture),
                float.Parse(((YamlScalarNode)rotSeq.Children[2]).Value ?? "0", CultureInfo.InvariantCulture));
        }
        else if (side == "left" && (urdfPath is null || (Path.GetDirectoryName(resolved) ?? "").Contains("left", StringComparison.OrdinalIgnoreCase)))
        {
            rootRot = new Vector3(0f, 0f, 180f);
        }

        XDocument doc = XDocument.Load(resolved);
        XElement robotEl = doc.Root ?? throw new InvalidDataException("Invalid URDF XML: missing root <robot>.");
        string robotName = (string?)robotEl.Attribute("name") ?? handModel;
        string urdfDir = Path.GetDirectoryName(resolved) ?? baseDir;

        var links = new Dictionary<string, UrdfLink>(StringComparer.Ordinal);
        foreach (XElement linkEl in robotEl.Elements("link"))
        {
            string lname = (string?)linkEl.Attribute("name") ?? string.Empty;
            var visuals = new List<UrdfVisual>();
            foreach (XElement visEl in linkEl.Elements("visual"))
            {
                XElement? meshEl = visEl.Element("geometry")?.Element("mesh");
                string? filename = (string?)meshEl?.Attribute("filename");
                if (meshEl is null || string.IsNullOrWhiteSpace(filename))
                    continue;

                string stlPath = ResolveUrdfMeshPath(urdfDir, filename);
                XElement? origEl = visEl.Element("origin");
                Vector3 vXyz = ParseVec3((string?)origEl?.Attribute("xyz"), Vector3.Zero);
                Vector3 vRpy = ParseVec3((string?)origEl?.Attribute("rpy"), Vector3.Zero);
                Vector3 vScale = ParseVec3((string?)meshEl.Attribute("scale"), Vector3.One);

                Vector3 rgb = shellRgb;
                string? rgbaStr = (string?)visEl.Element("material")?.Element("color")?.Attribute("rgba");
                if (!string.IsNullOrWhiteSpace(rgbaStr))
                {
                    string[] parts = rgbaStr.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3)
                    {
                        float r = float.Parse(parts[0], CultureInfo.InvariantCulture);
                        float g = float.Parse(parts[1], CultureInfo.InvariantCulture);
                        float b = float.Parse(parts[2], CultureInfo.InvariantCulture);
                        if (!(r > 0.97f && g > 0.97f && b > 0.97f))
                            rgb = new Vector3(r, g, b);
                    }
                }

                visuals.Add(new UrdfVisual(stlPath, vXyz, vRpy, vScale, rgb));
            }
            links[lname] = new UrdfLink(lname, visuals);
        }

        var joints = new Dictionary<string, UrdfJoint>(StringComparer.Ordinal);
        var childrenMap = new Dictionary<string, List<UrdfJoint>>(StringComparer.Ordinal);
        var childLinks = new HashSet<string>(StringComparer.Ordinal);
        var autoActive = new List<string>();

        foreach (XElement jEl in robotEl.Elements("joint"))
        {
            string jname = (string?)jEl.Attribute("name") ?? string.Empty;
            string jtype = (string?)jEl.Attribute("type") ?? "fixed";
            string parent = (string?)jEl.Element("parent")?.Attribute("link") ?? string.Empty;
            string child = (string?)jEl.Element("child")?.Attribute("link") ?? string.Empty;
            XElement? origEl = jEl.Element("origin");
            Vector3 jXyz = ParseVec3((string?)origEl?.Attribute("xyz"), Vector3.Zero);
            Vector3 jRpy = ParseVec3((string?)origEl?.Attribute("rpy"), Vector3.Zero);
            Vector3 jAxis = ParseVec3((string?)jEl.Element("axis")?.Attribute("xyz"), Vector3.Zero);

            XElement? limEl = jEl.Element("limit");
            double lower = limEl is not null && double.TryParse((string?)limEl.Attribute("lower"), CultureInfo.InvariantCulture, out double lo) ? lo : 0.0;
            double upper = limEl is not null && double.TryParse((string?)limEl.Attribute("upper"), CultureInfo.InvariantCulture, out double hi) ? hi : 0.0;

            UrdfMimic? mimic = null;
            XElement? mimEl = jEl.Element("mimic");
            if (mimEl is not null)
            {
                string mJoint = (string?)mimEl.Attribute("joint") ?? string.Empty;
                double mMult = double.TryParse((string?)mimEl.Attribute("multiplier"), CultureInfo.InvariantCulture, out double mm) ? mm : 1.0;
                double mOff = double.TryParse((string?)mimEl.Attribute("offset"), CultureInfo.InvariantCulture, out double mo) ? mo : 0.0;
                mimic = new UrdfMimic(mJoint, mMult, mOff);
            }

            var joint = new UrdfJoint(jname, jtype, parent, child, jXyz, jRpy, jAxis, lower, upper, mimic);
            joints[jname] = joint;
            if (!childrenMap.TryGetValue(parent, out var list))
            {
                list = [];
                childrenMap[parent] = list;
            }
            list.Add(joint);
            childLinks.Add(child);
            if ((jtype == "revolute" || jtype == "continuous") && mimic is null)
                autoActive.Add(jname);
        }

        string rootLink = links.Keys.FirstOrDefault(k => !childLinks.Contains(k))
            ?? links.Keys.FirstOrDefault()
            ?? "base_link";

        List<string> activeJoints = autoActive;
        if (urdfPath is null && meta is not null &&
            meta.Children.TryGetValue(new YamlScalarNode("active_joints"), out var ajNode) &&
            ajNode is YamlSequenceNode ajSeq && ajSeq.Children.Count > 0)
        {
            var metaActive = ajSeq.Children
                .OfType<YamlScalarNode>()
                .Select(n => n.Value ?? string.Empty)
                .Where(s => s.Length > 0)
                .ToList();
            if (metaActive.Count > 0 && metaActive.All(joints.ContainsKey))
                activeJoints = metaActive;
        }

        var activeIdxByJoint = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < activeJoints.Count; i++)
            activeIdxByJoint[activeJoints[i]] = i;

        var linkToAxis = new Dictionary<string, int>(StringComparer.Ordinal);
        var linkActiveDepth = new Dictionary<string, int>(StringComparer.Ordinal) { [rootLink] = 0 };

        void AssignAxes(string linkName, int? inheritedAxis, int activeDepth)
        {
            if (inheritedAxis.HasValue)
                linkToAxis[linkName] = inheritedAxis.Value;
            if (!childrenMap.TryGetValue(linkName, out var cjList))
                return;
            foreach (var j in cjList)
            {
                if (activeIdxByJoint.TryGetValue(j.Name, out int actIdx))
                {
                    int childDepth = activeDepth + 1;
                    linkActiveDepth[j.Child] = childDepth;
                    AssignAxes(j.Child, actIdx, childDepth);
                }
                else if (j.Mimic is not null && activeIdxByJoint.TryGetValue(j.Mimic.Joint, out int mimIdx))
                {
                    linkActiveDepth[j.Child] = 0;
                    AssignAxes(j.Child, mimIdx, activeDepth);
                }
                else
                {
                    linkActiveDepth[j.Child] = 0;
                    AssignAxes(j.Child, inheritedAxis, activeDepth);
                }
            }
        }

        AssignAxes(rootLink, null, 0);

        return new UrdfModel
        {
            RobotName = robotName,
            ModelKey = handModel,
            Direction = side == "left" ? "Left" : "Right",
            UrdfPath = resolved,
            RootLink = rootLink,
            Links = links,
            Joints = joints,
            ChildrenMap = childrenMap,
            ActiveJoints = activeJoints,
            LinkToAxis = linkToAxis,
            LinkActiveDepth = linkActiveDepth,
            RootRotationDeg = rootRot,
            ClampMimic = true,
            DriveMode = "urdf_limit",
        };
    }

    public static StlMesh? LoadStlMesh(string path)
    {
        if (!File.Exists(path))
            return null;

        byte[] raw = File.ReadAllBytes(path);
        if (raw.Length >= 84)
        {
            uint ntri = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(80, 4));
            long expected = 84L + (long)ntri * 50L;
            if (ntri > 0 && raw.Length == expected)
                return ParseBinaryStl(raw, (int)ntri);
            if (ntri > 0 && raw.Length >= expected && !LooksLikeAsciiStl(raw))
                return ParseBinaryStl(raw, (int)ntri);
        }

        return ParseAsciiStl(Encoding.ASCII.GetString(raw));
    }

    private static bool LooksLikeAsciiStl(byte[] raw)
    {
        if (raw.Length < 15) return false;
        string head = Encoding.ASCII.GetString(raw, 0, Math.Min(256, raw.Length));
        return head.TrimStart().StartsWith("solid", StringComparison.OrdinalIgnoreCase) &&
               head.Contains("facet", StringComparison.OrdinalIgnoreCase);
    }

    private static StlMesh ParseBinaryStl(byte[] raw, int ntri)
    {
        var verts = new float[ntri * 9];
        var nrms = new float[ntri * 9];
        ReadOnlySpan<byte> span = raw;

        for (int t = 0; t < ntri; t++)
        {
            int off = 84 + t * 50;
            // Skip stored normal at off..off+12; recompute clean face normal matching hand_3d_view.py
            float x1 = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 12, 4));
            float y1 = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 16, 4));
            float z1 = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 20, 4));
            float x2 = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 24, 4));
            float y2 = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 28, 4));
            float z2 = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 32, 4));
            float x3 = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 36, 4));
            float y3 = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 40, 4));
            float z3 = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 44, 4));

            var v1 = new Vector3(x1, y1, z1);
            var v2 = new Vector3(x2, y2, z2);
            var v3 = new Vector3(x3, y3, z3);
            Vector3 n = Vector3.Cross(v2 - v1, v3 - v1);
            float len = n.Length();
            if (len >= 1e-12f)
                n /= len;

            int dst = t * 9;
            verts[dst + 0] = x1; verts[dst + 1] = y1; verts[dst + 2] = z1;
            verts[dst + 3] = x2; verts[dst + 4] = y2; verts[dst + 5] = z2;
            verts[dst + 6] = x3; verts[dst + 7] = y3; verts[dst + 8] = z3;

            nrms[dst + 0] = n.X; nrms[dst + 1] = n.Y; nrms[dst + 2] = n.Z;
            nrms[dst + 3] = n.X; nrms[dst + 4] = n.Y; nrms[dst + 5] = n.Z;
            nrms[dst + 6] = n.X; nrms[dst + 7] = n.Y; nrms[dst + 8] = n.Z;
        }
        return new StlMesh(verts, nrms, ntri * 3);
    }

    private static StlMesh? ParseAsciiStl(string text)
    {
        var verts = new List<float>();
        var nrms = new List<float>();
        var tri = new Vector3[3];
        int triIdx = 0;

        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (!line.StartsWith("vertex ", StringComparison.OrdinalIgnoreCase))
                continue;
            string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4)
                continue;
            if (!float.TryParse(parts[1], CultureInfo.InvariantCulture, out float x) ||
                !float.TryParse(parts[2], CultureInfo.InvariantCulture, out float y) ||
                !float.TryParse(parts[3], CultureInfo.InvariantCulture, out float z))
                continue;

            tri[triIdx++] = new Vector3(x, y, z);
            if (triIdx == 3)
            {
                Vector3 n = Vector3.Cross(tri[1] - tri[0], tri[2] - tri[0]);
                float len = n.Length();
                if (len >= 1e-12f) n /= len;
                for (int k = 0; k < 3; k++)
                {
                    verts.Add(tri[k].X); verts.Add(tri[k].Y); verts.Add(tri[k].Z);
                    nrms.Add(n.X); nrms.Add(n.Y); nrms.Add(n.Z);
                }
                triIdx = 0;
            }
        }

        int vCount = verts.Count / 3;
        return vCount > 0 ? new StlMesh(verts.ToArray(), nrms.ToArray(), vCount) : null;
    }

    public static Dictionary<string, double> ComputeUrdfJointPositions(
        UrdfModel model,
        IReadOnlyList<int>? positionsCounts = null,
        IReadOnlyList<double>? anglesDeg = null)
    {
        var q = new Dictionary<string, double>(model.Joints.Count, StringComparer.Ordinal);
        for (int idx = 0; idx < model.ActiveJoints.Count; idx++)
        {
            string jname = model.ActiveJoints[idx];
            var j = model.Joints[jname];
            double u = 0.0;
            if (positionsCounts is not null && idx < positionsCounts.Count)
            {
                u = Math.Clamp(positionsCounts[idx] / (double)HandConstants.PositionMax, 0.0, 1.0);
            }
            else if (anglesDeg is not null && idx < anglesDeg.Count)
            {
                if (idx < HandConstants.Dh116sAxes.Count)
                {
                    var spec = HandConstants.Dh116sAxes[idx];
                    double span = Math.Max(1e-6, spec.MaxAngle - spec.MinAngle);
                    u = Math.Clamp((anglesDeg[idx] - spec.MinAngle) / span, 0.0, 1.0);
                }
                else
                {
                    double span = Math.Max(1e-6, j.Upper - j.Lower);
                    double rad = anglesDeg[idx] * Math.PI / 180.0;
                    u = Math.Clamp((rad - j.Lower) / span, 0.0, 1.0);
                }
            }
            q[jname] = j.Lower + u * (j.Upper - j.Lower);
        }

        // Resolve mimic joints (including multi-hop chains)
        for (int pass = 0; pass < 3; pass++)
        {
            foreach (var (jname, j) in model.Joints)
            {
                if (j.Mimic is not null && q.TryGetValue(j.Mimic.Joint, out double drvVal))
                {
                    double val = drvVal * j.Mimic.Multiplier + j.Mimic.Offset;
                    if (model.ClampMimic && j.Upper > j.Lower)
                        val = Math.Clamp(val, j.Lower, j.Upper);
                    q[jname] = val;
                }
                else if (!q.ContainsKey(jname))
                {
                    q[jname] = 0.0;
                }
            }
        }
        return q;
    }

    private static Matrix4x4 CreateAxisAngleSafe(Vector3 axis, float rad)
    {
        float len = axis.Length();
        if (len < 1e-12f || MathF.Abs(rad) < 1e-12f)
            return Matrix4x4.Identity;
        return Matrix4x4.CreateFromAxisAngle(axis / len, rad);
    }

    /// <summary>
    /// Compute exact 4x4 world transforms (System.Numerics row-vector convention matching
    /// resources.py column-vector Rz*Ry*Rx order: M_row = Transpose(M_col)).
    /// Vector3.Transform(localPos, world[link]) and world[link].Translation match Python exactly.
    /// </summary>
    public static Dictionary<string, Matrix4x4> ComputeUrdfWorldTransforms(
        UrdfModel model,
        IReadOnlyList<int>? positionsCounts = null,
        IReadOnlyList<double>? anglesDeg = null)
    {
        var q = ComputeUrdfJointPositions(model, positionsCounts, anglesDeg);
        return ComputeUrdfWorldTransformsFromQ(model, q);
    }

    public static Dictionary<string, Matrix4x4> ComputeUrdfWorldTransformsFromQ(
        UrdfModel model,
        IReadOnlyDictionary<string, double> q)
    {
        float rx = model.RootRotationDeg.X * (MathF.PI / 180f);
        float ry = model.RootRotationDeg.Y * (MathF.PI / 180f);
        float rz = model.RootRotationDeg.Z * (MathF.PI / 180f);

        // Column-vector: Rz @ Ry @ Rx  <==>  Row-vector: Rx * Ry * Rz
        Matrix4x4 rootTf = Matrix4x4.CreateRotationX(rx) *
                           Matrix4x4.CreateRotationY(ry) *
                           Matrix4x4.CreateRotationZ(rz);

        var world = new Dictionary<string, Matrix4x4>(model.Links.Count, StringComparer.Ordinal)
        {
            [model.RootLink] = rootTf,
        };

        void Dfs(string linkName)
        {
            Matrix4x4 parentTf = world[linkName];
            if (!model.ChildrenMap.TryGetValue(linkName, out var joints))
                return;
            foreach (var j in joints)
            {
                // Column-vector: parent @ T(xyz) @ Rz(yaw) @ Ry(pitch) @ Rx(roll) @ RotAxis(axis, q)
                // Row-vector   : RotAxis(axis, q) * Rx(roll) * Ry(pitch) * Rz(yaw) * T(xyz) * parent
                Matrix4x4 jointOrigin = Matrix4x4.CreateRotationX(j.OriginRpy.X) *
                                        Matrix4x4.CreateRotationY(j.OriginRpy.Y) *
                                        Matrix4x4.CreateRotationZ(j.OriginRpy.Z) *
                                        Matrix4x4.CreateTranslation(j.OriginXyz);

                Matrix4x4 local = jointOrigin;
                if (j.JointType is "revolute" or "continuous")
                {
                    float angle = q.TryGetValue(j.Name, out double qv) ? (float)qv : 0f;
                    local = CreateAxisAngleSafe(j.Axis, angle) * jointOrigin;
                }

                world[j.Child] = local * parentTf;
                Dfs(j.Child);
            }
        }

        Dfs(model.RootLink);
        return world;
    }

    public static (Vector3 OriginW, Vector3 AxisW, Vector3 RefW, Vector3 ChordDirW)? ComputeUrdfActiveJointMotion(
        UrdfModel model,
        int axisIndex,
        IReadOnlyList<int>? positionsCounts = null,
        IReadOnlyList<double>? anglesDeg = null,
        double sampleDeltaRad = 0.50)
    {
        if (axisIndex < 0 || axisIndex >= model.ActiveJoints.Count)
            return null;
        string jname = model.ActiveJoints[axisIndex];
        if (!model.Joints.TryGetValue(jname, out var joint))
            return null;

        var qNow = ComputeUrdfJointPositions(model, positionsCounts, anglesDeg);
        var worldNow = ComputeUrdfWorldTransformsFromQ(model, qNow);
        if (!worldNow.TryGetValue(joint.Parent, out var parentTf))
            return null;

        Matrix4x4 jointFrame = Matrix4x4.CreateRotationX(joint.OriginRpy.X) *
                               Matrix4x4.CreateRotationY(joint.OriginRpy.Y) *
                               Matrix4x4.CreateRotationZ(joint.OriginRpy.Z) *
                               Matrix4x4.CreateTranslation(joint.OriginXyz) *
                               parentTf;

        Vector3 originW = jointFrame.Translation;
        float axLen = joint.Axis.Length();
        Vector3 axisW = axLen > 1e-12f
            ? Vector3.TransformNormal(joint.Axis / axLen, jointFrame)
            : Vector3.UnitX;

        var descendants = new List<string>();
        void Collect(string lname)
        {
            descendants.Add(lname);
            if (model.ChildrenMap.TryGetValue(lname, out var cjs))
            {
                foreach (var cj in cjs)
                    Collect(cj.Child);
            }
        }
        Collect(joint.Child);

        string refLink = joint.Child;
        float bestDist = -1f;
        foreach (string lname in descendants)
        {
            if (!worldNow.TryGetValue(lname, out var tf))
                continue;
            float d = Vector3.Distance(tf.Translation, originW);
            if (d > bestDist)
            {
                bestDist = d;
                refLink = lname;
            }
        }

        Vector3 localProbe = bestDist < 0.008f ? new Vector3(0f, 0f, 0.035f) : Vector3.Zero;
        Vector3 refNow = Vector3.Transform(localProbe, worldNow[refLink]);

        double qCur = qNow.TryGetValue(jname, out double qv) ? qv : 0.0;
        double qA, qB;
        if (joint.Upper > joint.Lower + 1e-4)
        {
            qA = joint.Lower;
            qB = joint.Upper;
        }
        else
        {
            qA = qCur - sampleDeltaRad;
            qB = qCur + sampleDeltaRad;
        }

        Vector3 EvalQ(double val)
        {
            var qTmp = new Dictionary<string, double>(qNow, StringComparer.Ordinal) { [jname] = val };
            for (int pass = 0; pass < 3; pass++)
            {
                foreach (var (mn, mj) in model.Joints)
                {
                    if (mj.Mimic is not null && qTmp.TryGetValue(mj.Mimic.Joint, out double drv))
                    {
                        double mv = drv * mj.Mimic.Multiplier + mj.Mimic.Offset;
                        if (model.ClampMimic && mj.Upper > mj.Lower)
                            mv = Math.Clamp(mv, mj.Lower, mj.Upper);
                        qTmp[mn] = mv;
                    }
                }
            }
            var tfTmp = ComputeUrdfWorldTransformsFromQ(model, qTmp);
            return Vector3.Transform(localProbe, tfTmp[refLink]);
        }

        Vector3 pA = EvalQ(qA);
        Vector3 pB = EvalQ(qB);
        Vector3 chord = pB - pA;
        float cnorm = chord.Length();
        Vector3 chordDir;
        if (cnorm > 1e-6f)
        {
            chordDir = chord / cnorm;
        }
        else
        {
            Vector3 tang = Vector3.Cross(axisW, refNow - originW);
            float tnorm = tang.Length();
            chordDir = tnorm > 1e-6f ? tang / tnorm : new Vector3(0f, 0f, -1f);
        }

        return (originW, axisW, refNow, chordDir);
    }

    /// <summary>
    /// Project an active joint's positive-motion 3D chord into 2D screen unit vector (ux, uy)
    /// (+X right, +Y down), matching hand_3d_view.py compute_screen_drag_axis().
    /// </summary>
    public static (double Ux, double Uy) ComputeScreenDragAxis(
        UrdfModel model,
        int axisIndex,
        double yawDeg,
        double pitchDeg,
        double distance,
        Vector3 target,
        int width,
        int height,
        IReadOnlyList<int>? positionsCounts = null,
        IReadOnlyList<double>? anglesDeg = null)
    {
        var motion = ComputeUrdfActiveJointMotion(model, axisIndex, positionsCounts, anglesDeg);
        if (motion is null)
            return (0.0, 1.0);

        Vector3 chordDirW = motion.Value.ChordDirW;
        double yaw = yawDeg * Math.PI / 180.0;
        double pitch = pitchDeg * Math.PI / 180.0;
        var eye = new Vector3(
            (float)(target.X + distance * Math.Cos(pitch) * Math.Sin(yaw)),
            (float)(target.Y - distance * Math.Cos(pitch) * Math.Cos(yaw)),
            (float)(target.Z + distance * Math.Sin(pitch)));

        Vector3 f = target - eye;
        if (f.Length() < 1e-9f)
            return (0.0, 1.0);
        f = Vector3.Normalize(f);
        Vector3 up = Vector3.UnitZ;
        Vector3 s = Vector3.Cross(f, up);
        s = s.Length() < 1e-9f ? Vector3.UnitX : Vector3.Normalize(s);
        Vector3 u2 = Vector3.Cross(s, f);

        double sx = Vector3.Dot(chordDirW, s);
        double sy = -Vector3.Dot(chordDirW, u2);
        double norm = Math.Sqrt(sx * sx + sy * sy);
        return norm > 1e-3 ? (sx / norm, sy / norm) : (0.0, 1.0);
    }

    // YAML helpers
    private static string ReadYamlString(YamlMappingNode map, string key, string defaultVal)
    {
        if (map.Children.TryGetValue(new YamlScalarNode(key), out var node) && node is YamlScalarNode sc)
            return sc.Value ?? defaultVal;
        return defaultVal;
    }

    private static int ReadYamlInt(YamlMappingNode map, string key, int defaultVal)
    {
        string s = ReadYamlString(map, key, "");
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : defaultVal;
    }

    private static int[] ReadYamlIntArray(YamlMappingNode map, string key, int[] defaultVal)
    {
        if (!map.Children.TryGetValue(new YamlScalarNode(key), out var node) || node is not YamlSequenceNode seq)
            return defaultVal;
        var arr = new int[seq.Children.Count];
        for (int i = 0; i < seq.Children.Count; i++)
        {
            string s = (seq.Children[i] as YamlScalarNode)?.Value ?? "0";
            arr[i] = int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
        }
        return arr;
    }

    private static int[] ReadYamlRoundedIntArray(YamlMappingNode map, string key, int[] defaultVal)
    {
        if (!map.Children.TryGetValue(new YamlScalarNode(key), out var node) || node is not YamlSequenceNode seq)
            return defaultVal;
        var arr = new int[seq.Children.Count];
        for (int i = 0; i < seq.Children.Count; i++)
        {
            string s = (seq.Children[i] as YamlScalarNode)?.Value ?? "0";
            arr[i] = double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                ? (int)Math.Round(d, MidpointRounding.ToEven)
                : 0;
        }
        return arr;
    }
}
