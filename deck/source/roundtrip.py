"""Exercise the Linux engine with a generated M3MP archive. No game data."""
import ctypes as c,json,subprocess,tempfile,sys
from pathlib import Path
from struct import pack
engine=Path(sys.argv[1]).resolve()
z=c.CDLL('libzstd.so.1')
def archive(name,body):
    buf=c.create_string_buffer(len(body)+512)
    n=z.ZSTD_compress(buf,len(buf),body,len(body),3)
    assert n<len(buf)
    table=33+len(name)
    return pack('<4s7I',b'M3MP',1,1,table,0,len(body),32,0)+name+b'\0'+pack('<III',table+12,n,len(body))+buf.raw[:n]
with tempfile.TemporaryDirectory() as folder:
    root=Path(folder)
    blob=root/'data-0.blobset.pc'
    mapping=root/'map'
    backup=root/'backup'
    mod=root/'pack'
    plan=root/'plan'
    mod.mkdir()
    # Leave the backup directory absent to exercise first install.
    chunk=root/'ab'/'1234567890abcd'
    chunk.parent.mkdir()
    def run(*argv):
        p=subprocess.run([engine,*argv,'--blobset',blob,'--mapping',mapping,'--backup',backup],capture_output=True,text=True)
        assert p.returncode==0,(p.stdout,p.stderr)
        return json.loads(p.stdout.splitlines()[-1])
    for target,src,stock,new in [
        ('game/camera/gameplay_cameras_legacy.lua','cam.luac',b'\x1bLJ\x02\x0a'+bytes(8192),Path(sys.argv[2]).read_bytes()),
        ('noesis/workspace/views/hud/pascorehudcontrol.xaml','hud.xaml',b'<Grid/>',b'<Grid><Border/></Grid>')]:
        original=archive(target.encode(),stock)
        chunk.write_bytes(original)
        header=pack('<4sIQ4I',b'BLOB',1,0xab1234567890abcd,len(original),len(original),0,0)
        blob.write_bytes(header)
        run('index')
        (mod/src).write_bytes(new)
        anchor=target.split('/')[-1]
        (mod/'manifest.json').write_text(json.dumps(dict(id='test',files=[dict(src=src,dest='m3mp/'+anchor+'/'+target)])))
        plan.write_text(json.dumps(dict(apply=[dict(tag='test',preset=str(mod))])))
        result=run('switch','--plan',plan)
        assert backup.is_dir()
        assert chunk.read_bytes()!=original
        (backup/'apply-journal.json').unlink()
        plan.write_text(json.dumps(dict(remove=[dict(tag='test',entries=result['applied']['test'])])))
        run('switch','--plan',plan)
        assert chunk.read_bytes()==original and blob.read_bytes()==header
        (backup/'apply-journal.json').unlink()
        (backup/blob.name).unlink(missing_ok=True)
        print('Restored exactly',target)
