'use strict';
const fs=require('fs'),path=require('path'),home=require('os').homedir();
function dirs(p){try{return fs.readdirSync(p)}catch{return []}}
function read(p){try{return fs.readFileSync(p,'utf8')}catch{return ''}}
exports.running=()=>dirs('/proc').some(id=>/^\d+$/.test(id)&&/^cricket ?26/i.test(read('/proc/'+id+'/comm')));
exports.detect=()=>{
 const roots=new Set(['.steam/root','.steam/steam','.local/share/Steam','.var/app/com.valvesoftware.Steam/.local/share/Steam'].map(x=>path.join(home,x)));
 for(const p of [...roots])for(const m of read(path.join(p,'steamapps/libraryfolders.vdf')).matchAll(/"(?:path|\d+)"\s*"(\/[^"]+)"/gi))roots.add(m[1]);
 for(const parent of ['/run/media','/run/media/'+process.env.USER,'/media/'+process.env.USER])
   for(const dir of dirs(parent)){roots.add(path.join(parent,dir));roots.add(path.join(parent,dir,'SteamLibrary'))}
 const games=new Set();
 for(const p of roots){
   const apps=path.join(p,'steamapps');
   const folder=read(path.join(apps,'appmanifest_3468650.acf')).match(/"installdir"\s*"([^"/]+)"/i)?.[1];
   if(!folder||folder==='.'||folder==='..')continue;
   const game=path.join(apps,'common',folder);
   if(fs.existsSync(path.join(game,'data','data-0.blobset.pc')))games.add(fs.realpathSync(game));
 }
 return games.size===1?[...games][0]:null;
};
