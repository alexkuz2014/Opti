import {test} from 'node:test';
import assert from 'node:assert/strict';
const button={disabled:false,handler:null,addEventListener(type,fn){assert.equal(type,'click');this.handler=fn;}}, status={}, counts={hidden:false,children:[],replaceChildren(){this.children=[];},append(...nodes){this.children.push(...nodes);}};
globalThis.document={getElementById(id){return {scan:button,status,counts}[id]},createElement(tag){return {tag,textContent:''}}};
let calls=0, response=[];
globalThis.chrome={extension:{inIncognitoContext:false},tabs:{async query(filter){assert.deepEqual(filter,{});calls++;if(response instanceof Error)throw response;return response}}};
await import('../extension/popup.js');
test('actual popup click one-shot local query and exact no-sensitive display; failure clears old snapshot',async()=>{
 assert.equal(calls,0);response=[{id:1,incognito:false,active:true,pinned:false,audible:false,discarded:false,autoDiscardable:true,status:'complete',title:'SECRET',url:'https://private.invalid'}];
 await button.handler();assert.equal(calls,1);assert.equal(counts.hidden,false);assert.equal(button.disabled,false);
 assert.equal(counts.children.length,16);assert.equal(counts.children[1].textContent,'1');assert.doesNotMatch(JSON.stringify(counts.children),/SECRET|private\.invalid/);
 response=new Error('sensitive raw error');await button.handler();assert.equal(calls,2);assert.equal(counts.hidden,true);assert.equal(counts.children.length,0);assert.doesNotMatch(status.textContent,/sensitive/);
 chrome.extension.inIncognitoContext=true;await button.handler();assert.equal(calls,2);assert.equal(counts.hidden,true);
});
