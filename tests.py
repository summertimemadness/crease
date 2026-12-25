"""Run with tests.py PATH_TO_CREASE [optional local Pack Studio texture zip]."""
import os, json, subprocess, struct, tempfile, sys, zipfile
from pathlib import Path
from struct import pack
with tempfile.TemporaryDirectory() as tmp:
    home=Path(tmp)
    exe=[str(Path(sys.argv[1]).resolve())]
    if exe[0].endswith('.dll'): exe.insert(0,'dotnet')
    def run(*args,code=0,fault=''):
        p=subprocess.run([*exe,*args],env=dict(os.environ,HOME=tmp,C26_TEST_FAULT=fault),text=True,capture_output=True)
        assert p.returncode==code,(args,p.stdout,p.stderr,p.returncode)
        return p.stdout.strip()
    steam=home/'.local/share/Steam/steamapps'
    steam.mkdir(parents=True)
    apps=home/'SD Card/steamapps'
    game=apps/'common/Cricket 26'
    data=game/'data'
    (data/'ab').mkdir(parents=True)
    (apps/'appmanifest_3468650.acf').write_text('"installdir" "Cricket 26"')
    (steam/'libraryfolders.vdf').write_text(f'"1" {{ "path" "{apps.parent}" }}')
    blob=data/'data-0.blobset.pc'
    assets=[(b'RIFFtest-original',b''),(b'RIFFtwo',b'')]
    def make(name,i):
        f=home/(name+'.c26pack')
        with zipfile.ZipFile(f,'w') as z:
            z.writestr('manifest.json',json.dumps(dict(id=name,files=[dict(src='asset.wem',dest=f'sound/wem/{i}.wem')])))
            z.writestr('asset.wem',b'RIFFchanged')
        return f
    a,b,c=make('first',0),make('second',1),make('collision',0)
    if len(sys.argv)>2:
        archive=sys.argv[2]
        with zipfile.ZipFile(archive) as z: manifest=json.loads(z.read('manifest.json'))
        for f in manifest['files']:
            assets.append((pack('<5I',4,4,1,20,128)+b'conv/fake/'+f['dest'].split('/')[-1].encode()+b'.dds\0',b'DDS '+bytes(124)))
    blob.write_bytes(b'BLOB'+pack('<I',len(assets))+b''.join(pack('<Q',0xab00000000000000+i) for i in range(len(assets)))+b''.join(pack('<4I',len(x),len(x),len(y),len(y)) for x,y in assets))
    for i,(x,y) in enumerate(assets): (data/'ab'/f'{i:014x}').write_bytes(x+y)
    def snapshot():return {f:f.read_bytes() for f in data.rglob('*') if f.is_file()}
    stock=snapshot()
    assert run('detect')==str(game)
    (steam/'libraryfolders.vdf').unlink()
    (steam/'common').symlink_to(apps/'common')
    (steam/'appmanifest_3468650.acf').write_text('"installdir" "Cricket 26"')
    assert run('detect')==str(game)
    run('install',a);run('check','first');assert snapshot()==stock
    if 'dotnet' in exe:
        for fault in ('journal','install:0','header:0','verify','commit'):
            run('enable','first',fault=fault,code=97)
            assert ('ON ' in run('list'))==(fault=='commit')
            run('restore');assert snapshot()==stock
        print('5 crash recovery checks passed')
    run('enable','first');run('apply',b);run('install',c)
    before=snapshot(); run('enable','collision',code=1);assert snapshot()==before
    run('disable','first');assert (data/'ab'/'00000000000000').read_bytes()==assets[0][0]
    run('enable','first')
    backup=game/'.crease/backup/ab/00000000000000'
    orig=backup.read_bytes();backup.write_bytes(bytes(len(orig)))
    run('restore',code=1);backup.write_bytes(orig)
    run('uninstall','second');run('restore');assert snapshot()==stock
    with zipfile.ZipFile(home/'bad.zip','w') as z:z.writestr('../escaped.dds',b'bad')
    run('install',home/'bad.zip',code=1)
    print('Detection, lifecycle, conflict, backup integrity and traversal checks passed')
    if len(sys.argv)>2:
        run('apply',archive)
        assert all(p.read_bytes()!=stock[p] for p in sorted((data/'ab').iterdir())[2:])
        run('restore');assert snapshot()==stock
        print(manifest['id'],len(manifest['files']),'textures changed and restored exactly')
