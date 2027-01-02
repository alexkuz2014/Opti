// Deliberately separate source-only Dev-channel contract. Private memory is a process
// metric, not RAM per task. Shared/unknown mapping stays unknown; even one observed
// tab task does not prove that the renderer contains only resources owned by that tab.
export function summarizeProcessMemory(rows) {
  if(!Array.isArray(rows) || rows.length>512) return null;
  const seen=new Set();
  const output={processes:0,observedPrivateBytes:0,measured:0,unknown:0,singleObservedTabTask:0,multipleObservedTabTasks:0,extensionProcessType:0,otherOrUnknownTasks:0};
  for(const row of rows) {
    if(!row || !Number.isSafeInteger(row.id) || row.id<0 || seen.has(row.id)) return null;
    seen.add(row.id);output.processes++;
    if(Number.isSafeInteger(row.privateMemory) && row.privateMemory>=0 && row.privateMemory<=2**48) {
      const sum=output.observedPrivateBytes+row.privateMemory;
      if(!Number.isSafeInteger(sum)) return null;
      output.observedPrivateBytes=sum;output.measured++;
    } else output.unknown++;
    if(row.type==='extension') output.extensionProcessType++;
    if(row.type!=='renderer' || !Array.isArray(row.tasks) || row.tasks.length===0 || row.tasks.length>256) { output.otherOrUnknownTasks++;continue; }
    const ids=row.tasks.map(t=>t?.tabId);
    if(ids.some(id=>!Number.isSafeInteger(id)||id<0)) {output.otherOrUnknownTasks++;continue;}
    if(new Set(ids).size===1) output.singleObservedTabTask++;
    else output.multipleObservedTabTasks++;
  }
  return Object.freeze(output);
}
