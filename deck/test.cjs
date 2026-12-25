'use strict';
const assert=require('node:assert/strict'),fs=require('node:fs'),os=require('node:os'),path=require('node:path');
const {packs,compareFile}=require('./resources/app/broadcast');
for(const p of packs){
  const file={_idRow:p.id,_tsDateAdded:1,_sAvResult:'clean'};
  const page={_idRow:p.mod,_aFiles:[file]};
  assert.equal(compareFile(p,page),'current');
  page._aFiles.push({...file,_idRow:p.id+1,_tsDateAdded:2});
  assert.equal(compareFile(p,page),'changed');
  page._aFiles=[];
  assert.equal(compareFile(p,page),'unavailable');
  assert.equal(compareFile(p,null),'unknown');
}
const home=fs.mkdtempSync(path.join(os.tmpdir(),'crease-'));
try {
  process.env.HOME=home;
  const steam=path.join(home,'.local/share/Steam/steamapps'), card=path.join(home,'Steam Library');
  const apps=path.join(card,'steamapps'),game=path.join(apps,'common','Cricket 26');
  fs.mkdirSync(steam,{recursive:true});
  fs.mkdirSync(path.join(game,'data'),{recursive:true});
  fs.writeFileSync(path.join(steam,'libraryfolders.vdf'),'"path" "'+card+'"');
  fs.writeFileSync(path.join(apps,'appmanifest_3468650.acf'),'"installdir" "Cricket 26"');
  fs.writeFileSync(path.join(game,'data','data-0.blobset.pc'),'');
  assert.equal(require('./resources/app/linux').detect(),fs.realpathSync(game));
} finally {fs.rmSync(home,{recursive:true,force:true})}
console.log('Passed listing and Steam library checks');
