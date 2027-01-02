import {summarizeTabs} from './lens.js';
const button=document.getElementById('scan'), status=document.getElementById('status'), counts=document.getElementById('counts');
const labels={total:'Вкладки',active:'Активные',pinned:'Закреплённые',audible:'Со звуком',discarded:'Выгруженные',loading:'Загружаются',notAutoDiscardable:'Автовыгрузка не разрешена',unknown:'Неполные сведения'};
button.addEventListener('click',async()=>{
  if(button.disabled)return;
  button.disabled=true;counts.hidden=true;counts.replaceChildren();status.textContent='Проверяем…';
  try {
    // No tabs/host permissions: do not request titles or URLs. A regular profile
    // only; if incognito appears unexpectedly, fail closed without rendering.
    if(chrome.extension.inIncognitoContext) throw new Error('unavailable');
    const result=summarizeTabs(await chrome.tabs.query({}));
    if(!result) throw new Error('unavailable');
    for(const [key,label] of Object.entries(labels)) {
      const dt=document.createElement('dt'),dd=document.createElement('dd');
      dt.textContent=label;dd.textContent=String(result[key]);counts.append(dt,dd);
    }
    counts.hidden=false;status.textContent='Снимок вкладок. Объём памяти по вкладкам недоступен.';
  } catch { status.textContent='Не удалось получить снимок вкладок.'; }
  finally {button.disabled=false;}
});
