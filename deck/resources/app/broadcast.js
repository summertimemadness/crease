"use strict";
const path=require('node:path'),fs=require('node:fs'),crypto=require('node:crypto');
const {execFile}=require('node:child_process');
const packs=require('./broadcast.json');
async function acquire(pack,cache){
  if(!packs.includes(pack)) throw Error('Unknown download');
  fs.mkdirSync(cache,{recursive:true,mode:0o700});
  const output=path.join(cache,String(pack.id)+'.c26pack');
  const valid=file=>fs.existsSync(file)&&fs.statSync(file).size<4000000&&crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex')===pack.sha;
  if(valid(output))return output;
  const temp=output+'.'+crypto.randomUUID();
  try{
    await new Promise((resolve,reject)=>execFile('/usr/bin/curl',['-q','-fsSL','--proto','=https','--proto-redir','=https','--retry','2','--retry-delay','2','--max-time','45','--max-filesize','4000000','--output',temp,'https://gamebanana.com/dl/'+pack.id],{timeout:155000},err=>err?reject(err):resolve()));
    if(!valid(temp))throw Error('GameBanana file has changed. The unverified download was discarded.');
    fs.renameSync(temp,output);return output;
  }finally{fs.rmSync(temp,{force:true})}
}
module.exports={acquire,packs};

// Compare file IDs because GameBanana page versions can differ from pack manifests.
function compareFile(pack, page) {
  if (page?._idRow !== pack.mod || !Array.isArray(page._aFiles)) return 'unknown';
  const active = page._aFiles.filter(f => !f._bIsArchived && Number.isSafeInteger(f._idRow));
  if (!active.length) return 'unavailable';
  const current = active.find(f => f._idRow === pack.id);
  if (!current) return 'changed';
  if (current._sAvResult && current._sAvResult !== 'clean') return 'unavailable';
  return active.some(f => f._tsDateAdded > current._tsDateAdded) ? 'changed' : 'current';
}
async function check(pack) {
  if (!packs.includes(pack)) throw Error('Unknown listing');
  try {
    const json = await new Promise((resolve,reject)=>execFile('/usr/bin/curl',
      ['-q','-fsS','--proto','=https','--max-time','6','--max-filesize','2000000',
       'https://gamebanana.com/apiv11/Mod/'+pack.mod+'/ProfilePage'],
      {timeout:7500,maxBuffer:2000000},(err,data)=>err?reject(err):resolve(data)));
    return compareFile(pack,JSON.parse(json));
  } catch { return 'unknown'; }
}
Object.assign(module.exports,{check,compareFile});
