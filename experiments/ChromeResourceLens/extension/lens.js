// A one-shot inventory of non-sensitive metadata. Never claim these counts are memory.
export function summarizeTabs(tabs) {
  if (!Array.isArray(tabs) || tabs.length > 2000) return null;
  const result={total:0,active:0,pinned:0,audible:0,discarded:0,loading:0,notAutoDiscardable:0,unknown:0};
  const seen=new Set();
  for(const tab of tabs) {
    if (!tab || tab.incognito !== false || !Number.isSafeInteger(tab.id) || tab.id<0 || seen.has(tab.id)) return null;
    seen.add(tab.id);result.total++;
    let unknown=false;
    for (const key of ['active','pinned','audible','discarded']) {
      if(typeof tab[key] !== 'boolean') unknown=true;
      else if(tab[key]) result[key]++;
    }
    if(typeof tab.autoDiscardable !== 'boolean') unknown=true;
    else if(!tab.autoDiscardable) result.notAutoDiscardable++;
    if(tab.status==='loading') result.loading++;
    else if(tab.status!=='complete' && tab.status!=='unloaded') unknown=true;
    if(unknown) result.unknown++;
  }
  return Object.freeze(result);
}
