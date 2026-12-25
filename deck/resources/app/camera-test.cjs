// Run with local ZIPs as arguments, in the packaged application.
const fs=require('fs'),os=require('os'),path=require('path'),cp=require('child_process'),assert=require('assert');
const packs=require('./packs'),host=require('./camera/host'),cam=require('./camera/source');
const root=path.dirname(__dirname), tools=path.join(root,'luatools');
const files=host.FILES;
const option='local var_0_1 = arg_0_0 == native.MatchSettingsCameraSet.BroadcastDynamic:toInt()\n';
const sources={
 [files.general]:option.repeat(2),[files.paused]:option,
 [files.settings]:`local var_0_0 = {{value=1},{value = native.MatchSettingsCameraSet.BroadcastDynamic:toInt(), label = native.Localise("CameraSet_BroadcastDynamic")}}
local var_0_1 = function(a,b,c,d,e,f) f.valueList=d return f end
local var_0_2 = {}
cameraSet = var_0_1("CameraOption_CameraSet", "cameraSet", var_0_2.cameraSet, var_0_0, false, {reCreateCameraMenuItems = true})`,
 [files.cameras]:`import("game.camera.stadiumscreenshot_camera")
local var_0_1 = 1
local transitions = {
	BroadcastDynamic = {Fielding = var_0_1 * 2}
}
local function GameplayBroadcastDynamic() return {} end
Class("GameplayCamerasLegacy",function(arg_1_0,a,b,ctx)
	local var_1_0 = GameplayBroadcastDynamic()
	arg_1_0.broadcastDynamic = var_1_0
	local var_1_1 = {"BroadcastDynamic"}
	arg_1_0.groups = {}
`+[0,1,2].map((i)=>`	local dict${i} = {
		BroadcastDynamic = var_1_0
	}
`).join('')+`	for i,k in ipairs({"bowling","batting","fielding","running","bowling2p","fielding2p"}) do
		arg_1_0.groups[k]=gameplay_camera_group.GameplayCameraGroup(nil,"BroadcastDynamic",({dict0,dict1,dict2})[1+(i%3)],{},var_1_1)
	end
	arg_1_0:setCameraTypeForGroup(ctx)
end)
function GameplayCamerasLegacy:getGameplayCameraFromPreset(set)
 local g={}
 native.NCameraSettings.getCameraSetGroup(g,set)
 return g
end
function GameplayCamerasLegacy.setCameraTypeForGroup(arg_2_0,ctx)
	local var_2_1=ctx.primaryPartyMemberSettings
	local var_2_2
	local var_2_3 = native.MatchSettingsCameraSet:fromInt(var_2_1.cameraSet)

	if var_2_3 == native.MatchSettingsCameraSet.Custom then
		var_2_2 = arg_2_0:getGameplayCameraFromSettings(var_2_1)
	else
		var_2_2 = arg_2_0:getGameplayCameraFromPreset(var_2_3)
	end
	for k,g in pairs(arg_2_0.groups) do
		assert(g:getCameraType())
		g:setCameraType(tostring(var_2_2[k] or var_2_2.bowling))
	end
end
function GameplayCamerasLegacy.registerWithMatchSim(arg_3_0,sim)
	local callbacks={}
	local function arg_3_1(c)
		if c.registerWithMatchSim then c:registerWithMatchSim(sim) table.insert(callbacks,c) end
	end
	arg_3_1(arg_3_0.broadcastDynamic)
	sim:registerOnPreWipe(function() for _,c in ipairs(callbacks) do c:onPreWipe() end end)
end`
};
async function test(work){
 const cameras=[];
 for(const zip of process.argv.slice(2)){
  const res=await packs.importPack(path.resolve(zip),work);
  assert(res.ok,res.error);
  const dir=path.join(work,res.id),m=JSON.parse(fs.readFileSync(path.join(dir,'manifest.json')));
  const d=packs.readCameraDirector(dir,m);assert(d.ok,d.error);
  cameras.push({id:110+cameras.length,label:m.camera.label,director:cam.directorSource(cam.readRuntime({packaged:true,resourcesPath:root}),d.director)});
  const built=host.build({sources,cameras});
  const lua=(...args)=>cp.execFileSync(path.join(tools,'luajit'),args,{stdio:'inherit',env:{...process.env,LUA_PATH:path.join(tools,'?.lua')+';;'}});
  for(const [f,content] of Object.entries(built)){
   const out=path.join(work,f);fs.mkdirSync(path.dirname(out),{recursive:true});
   fs.writeFileSync(out+'.src',content);lua('-b',out+'.src',out);
  }
  lua(path.join(__dirname,'camera/harness.lua'),work,cameras.map(c=>c.id+'|'+c.label).join(';'));
 }
 assert(cameras.length);
}
const work=fs.mkdtempSync(path.join(os.tmpdir(),'camera-test-'));
test(work).finally(()=>fs.rmSync(work,{recursive:true,force:true}));
