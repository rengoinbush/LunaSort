"""Updates one plugin in repo.json and leaves the other plugins in it alone.

update_repo.py <repo.json> <manifest.json> <version> <stable|testing> <zip url> <owner/repo>
"""
import json, os, sys, time

path, manifest, v, channel, url, repo = sys.argv[1:7]
m = json.load(open(manifest, encoding='utf-8'))
plugins = json.load(open(path, encoding='utf-8')) if os.path.exists(path) else []
entry = next((e for e in plugins if e.get("InternalName") == m["InternalName"]), None)
if entry is None:
    entry = {}
    plugins.append(entry)
ver = lambda s: tuple(int(x) for x in s.split('.'))
common = {
    "Author": m["Author"], "Name": m["Name"], "InternalName": m["InternalName"],
    "Description": m["Description"], "Punchline": m.get("Punchline", ""),
    "ApplicableVersion": m.get("ApplicableVersion", "any"), "Tags": m.get("Tags", []),
    "RepoUrl": m.get("RepoUrl", f"https://github.com/{repo}"), "IsHide": "False", "IsTestingExclusive": "False",
    "DownloadCount": 0, "LastUpdate": int(time.time()),
}
if channel == "testing":
    if not entry.get("AssemblyVersion"):
        sys.exit("No stable version published yet; publish a stable version first.")
    entry.update({k: val for k, val in common.items() if k not in ("Description", "Punchline")})
    entry["TestingAssemblyVersion"] = v
    entry["TestingDalamudApiLevel"] = m["DalamudApiLevel"]
    entry["DownloadLinkTesting"] = url
else:
    entry.update(common)
    entry.update({"AssemblyVersion": v, "DalamudApiLevel": m["DalamudApiLevel"],
                  "DownloadLinkInstall": url, "DownloadLinkUpdate": url})
    # Drop a testing version that is no newer than the new stable one.
    tv = entry.get("TestingAssemblyVersion")
    if not tv or ver(tv) <= ver(v):
        for k in ("TestingAssemblyVersion", "TestingDalamudApiLevel"):
            entry.pop(k, None)
        entry["DownloadLinkTesting"] = url
json.dump(plugins, open(path, 'w', encoding='utf-8'), indent=2)
print(json.dumps(entry, indent=2))
