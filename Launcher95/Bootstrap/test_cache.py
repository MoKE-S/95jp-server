from pathlib import Path
import subprocess,zipfile,hashlib,json,os,uuid
LAUNCHER=Path(__file__).resolve().parents[1];AUD=LAUNCHER/'out/cache-tests';AUD.mkdir(parents=True,exist_ok=True);WORK=AUD/uuid.uuid4().hex[:8];WORK.mkdir(parents=True)
CACHE=WORK/'cache';CACHE.mkdir(exist_ok=True)
SOURCE=LAUNCHER/'Bootstrap/Program.cs'
source=SOURCE.read_text(encoding='utf-8')
needle='Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MoJie95", "Launcher", "cache")'
assert needle in source
source=source.replace(needle,'@"'+str(CACHE)+'"')
(WORK/'Bootstrap.cs').write_text(source,encoding='utf-8')
framework=Path(os.environ.get('WINDIR','C:/Windows'))/'Microsoft.NET/Framework64/v4.0.30319'
checks=[]
def check(ok,name):
    assert ok,name
    checks.append(name);print('PASS',name,flush=True)
def build(label,malicious=False):
    archive=WORK/(label+'.zip')
    with zipfile.ZipFile(archive,'w',compression=zipfile.ZIP_DEFLATED) as z:
        if malicious:z.writestr('../escape.txt','must-not-write')
        else:
            z.writestr('Dfo95.Launcher.exe','synthetic-not-executed')
            z.writestr('Dfo95.Launcher.Host.exe','synthetic-not-executed')
    identity=hashlib.sha256(archive.read_bytes()).hexdigest()
    constant=WORK/(label+'.cs');constant.write_text('static class PackageIdentity { public const string Hash = "'+identity+'"; }',encoding='utf-8')
    exe=WORK/(label+'.exe')
    cmd=[str(framework/'csc.exe'),'/nologo','/target:winexe','/platform:x64','/out:'+str(exe),'/reference:'+str(framework/'System.IO.Compression.dll'),'/reference:'+str(framework/'System.IO.Compression.FileSystem.dll'),'/reference:System.Windows.Forms.dll','/resource:'+str(archive)+',LauncherPayload.zip',str(WORK/'Bootstrap.cs'),str(constant)]
    r=subprocess.run(cmd,capture_output=True);assert r.returncode==0,r.stdout.decode(errors='replace')
    return exe,identity
def run(exe,name,expected=0):
    receipt=WORK/(name+'.json');r=subprocess.run([str(exe),'--prepare-only',str(receipt)],timeout=20)
    check(r.returncode==expected,name+'_exit')
    return json.loads(receipt.read_text(encoding='utf-8-sig')) if expected==0 else receipt.read_text(encoding='utf-8-sig')
exe,identity=build('good');first=run(exe,'first');check(first['extracted'],'first_extracts')
target=Path(first['cache']);mtime=(target/'Dfo95.Launcher.exe').stat().st_mtime_ns
again=run(exe,'again');check(not again['extracted'] and again['cache']==first['cache'] and (target/'Dfo95.Launcher.exe').stat().st_mtime_ns==mtime,'same_package_reuses_cache_without_rewrite')
foreign=CACHE/'unknown-directory';foreign.mkdir(exist_ok=True);(foreign/'keep.txt').write_text('outside-owned-version')
data=WORK/'user';data.mkdir(exist_ok=True);(data/'preferences.json').write_text('personal-config')
seeds=[]
for char,stamp in [('a',100),('b',300),('c',200)]:
    folder=CACHE/(char*64);folder.mkdir(exist_ok=True);(folder/'.complete').write_text(char*64);(folder/'.last-use').write_text('fixture');os.utime(folder/'.last-use',(stamp,stamp));seeds.append(folder)
with (seeds[0]/'.lease').open('w+b') as held:
    run(exe,'held')
    check(seeds[0].exists() and seeds[1].exists() and not seeds[2].exists(),'cleanup_keeps_active_version_and_one_previous')
run(exe,'released');check(not seeds[0].exists() and seeds[1].exists(),'released_old_version_cleaned_next_start')
partial=CACHE/('d'*64+'.partial-'+'e'*32);partial.mkdir(exist_ok=True);(partial/'unfinished').write_text('fixture')
run(exe,'partial');check(not partial.exists(),'unfinished_owned_extract_cleaned')
check((foreign/'keep.txt').exists() and (data/'preferences.json').read_text()=='personal-config','unknown_directory_and_user_data_preserved')
(target/'.complete').unlink();repaired=run(exe,'repair');check(repaired['extracted'] and (target/'.complete').read_text()==identity,'incomplete_cache_repair_is_recoverable')
(target/'Dfo95.Launcher.Host.exe').unlink();repaired=run(exe,'missing-member')
check(repaired['extracted'] and (target/'Dfo95.Launcher.Host.exe').exists(),'deleted_member_automatically_restored')
bad,badid=build('bad',True);error=run(bad,'traversal',1)
check('InvalidDataException' in error and not (CACHE/'escape.txt').exists() and not (WORK/'escape.txt').exists(),'archive_cannot_write_outside_own_stage')
check(not (CACHE/badid).exists(),'invalid_package_never_marked_complete')
last=run(exe,'after-bad');check(not last['extracted'],'failed_package_does_not_lock_normal_start')
record={'cases':len(checks),'passed':len(checks),'checks':checks,'cache_root':str(CACHE),'source_sha256':hashlib.sha256(SOURCE.read_bytes()).hexdigest(),'desktop_or_game_started':False}
(AUD/'cache-tests.json').write_text(json.dumps(record,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
print('Cache tests passed:',len(checks))
