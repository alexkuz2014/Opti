import {test} from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {summarizeTabs} from '../extension/lens.js';
import {summarizeProcessMemory} from '../research/processes.js';
const tab=(id,extra={})=>({id,incognito:false,active:false,pinned:false,audible:false,discarded:false,autoDiscardable:true,status:'complete',...extra});
test('single snapshot exact known and unknown overlapping counts, no URL or title retained',()=>{
 const result=summarizeTabs([tab(1,{active:true,pinned:true,title:'SECRET',url:'https://private.invalid'}),tab(2,{audible:true,autoDiscardable:false}),tab(3,{discarded:true,status:'unloaded'}),tab(4,{status:'loading',audible:undefined})]);
 assert.deepEqual(result,{total:4,active:1,pinned:1,audible:1,discarded:1,loading:1,notAutoDiscardable:1,unknown:1});
 assert.doesNotMatch(JSON.stringify(result),/SECRET|private\.invalid|\bid\b/);
});
test('reject incognito, missing identity, duplicate identity and unbounded scans',()=>{
 for(const input of [[tab(1,{incognito:true})],[tab(1,{incognito:undefined})],[tab(1),tab(1)],[tab(undefined)],Array.from({length:2001},(_,i)=>tab(i)),null]) assert.equal(summarizeTabs(input),null);
});
test('zero and unknown are not interchangeable',()=>{
 assert.equal(summarizeTabs([]).total,0); assert.equal(summarizeTabs([tab(1,{audible:undefined})]).unknown,1);
});
test('shared renderer private memory counted once; unmapped and extension types not attributed to tabs',()=>{
 const result=summarizeProcessMemory([{id:1,type:'renderer',privateMemory:100,tasks:[{tabId:1},{tabId:2}]},{id:2,type:'renderer',privateMemory:200,tasks:[{tabId:1},{tabId:1}]},{id:3,type:'extension',privateMemory:300,tasks:[{title:'Secret extension'}]},{id:4,type:'renderer',tasks:[{tabId:2},{title:'subframe'}]}]);
 assert.deepEqual(result,{processes:4,observedPrivateBytes:600,measured:3,unknown:1,singleObservedTabTask:1,multipleObservedTabTasks:1,extensionProcessType:1,otherOrUnknownTasks:2}); assert.doesNotMatch(JSON.stringify(result),/Secret|tabId/);
});
test('reject duplicate process and arithmetic overflow; missing memory stays unknown',()=>{
 assert.equal(summarizeProcessMemory([{id:1},{id:1}]),null);
 assert.equal(summarizeProcessMemory(Array.from({length:40},(_,id)=>({id,privateMemory:2**48}))),null);
 assert.equal(summarizeProcessMemory([{id:0,privateMemory:-1}]).unknown,1);
 assert.equal(summarizeProcessMemory([{id:0,privateMemory:0}]).measured,1);
});
test('permissionless popup manifest; no background, host, debugger or native APIs',()=>{
 const m=JSON.parse(readFileSync(new URL('../extension/manifest.json',import.meta.url)));
 assert.deepEqual(Object.keys(m).sort(),['action','description','manifest_version','name','version']);
 const source=readFileSync(new URL('../extension/popup.js',import.meta.url),'utf8');
 assert.equal((source.match(/chrome\.tabs\.query\(\{\}\)/g)||[]).length,1);
 assert.doesNotMatch(source,/tabs\.(discard|reload|remove|update)|debugger|connectNative|sendNativeMessage|fetch\(|XMLHttpRequest|\.url|\.title/);
});
