'use strict';
const fs=require("fs"),path=require('path'),os=require("os"),cp=require('child_process'),assert=require('assert');
const lib=require('./packs'), cam=require('./camera/source'), host=require('./camera/host'),hud=require('./hud/compile-core'),gb=require('./broadcast');
const resourcesPath=path.dirname(__dirname),tools=path.join(resourcesPath,'luatools');
const work=fs.mkdtempSync(path.join(os.tmpdir(),'ec-test-'));
(async()=>{
 try{
 for(let p of gb.packs){
  const z=await gb.acquire(p,work);
  const r=await lib.importPack(z,path.join(work,'library'));assert(r.ok,r.error);
  const dir=path.join(work,'library',r.id);
  const manifest=JSON.parse(fs.readFileSync(path.join(dir,'manifest.json')));
  if(p.kind==='camera'){
   const d=lib.readCameraDirector(dir,manifest);assert(d.ok,d.error);
   const runtime=cam.readRuntime({packaged:true,resourcesPath});
   const src=cam.directorSource(runtime,d.director);assert(host.labelOk(manifest.camera.label));
   const input=path.join(work,r.id+'.lua'),output=input+'c';
   fs.writeFileSync(input,src);
   cp.execFileSync(path.join(tools,'luajit'),['-b',input,output],{env:{...process.env,LUA_PATH:path.join(tools,'?.lua')+';;'}});
   assert.equal(fs.readFileSync(output).subarray(0,5).toString('hex'),'1b4c4a020a');
   console.log('Compiled',manifest.camera.label,fs.statSync(output).size);
   cp.execFileSync(path.join(tools,'luajit-decompiler-v2'),[output,'-s','-f','-o',path.join(work,'check')]);
   assert(fs.existsSync(path.join(work,'check',r.id+'.lua')));
  }else{
   const d=lib.readHudDesign(dir,manifest);assert(d.ok,d.error);
   const x=hud.backgroundXaml(d.design.shapes,d.design,new Set(d.design.shapes.map(x=>x.font)));
   assert(x.includes('DataTemplate'));console.log('Generated HUD background',r.id,x.length)
  }
 }
 }finally{fs.rmSync(work,{recursive:true,force:true})}
})().catch(err=>{console.error(err);process.exitCode=1});
