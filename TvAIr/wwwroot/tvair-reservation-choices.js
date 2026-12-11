(() => {
  let columns=[], failed=false, flight=null, revision=0, queued=false, lastSignature='';
  const table=()=>document.getElementById('rsv-table');
  function mount(){
    const host=table();if(!host)return;
    const active=host.getAttribute('data-table-schema')!=='log'?columns:[];
    const keys=new Set(active.map(c=>c.pluginId));
    for(const node of host.querySelectorAll('[data-choice-column]'))if(!keys.has(node.dataset.choiceColumn))node.remove();
    host.style.setProperty('--rsv-choice-columns',active.map(()=> 'minmax(90px,140px)').join(' '));
    for(const tr of host.querySelectorAll('tr')){
      const priority=tr.querySelector('[data-cell-role="priority-metadata"]');if(!priority)continue;
      const id=Number(tr.dataset.reservationId), header=tr.parentElement.tagName==='THEAD';
      for(const column of active){
        const data=column.snapshot, row=data.rows.find(r=>r.reservationId===id);
        let cell=Array.from(tr.children).find(n=>n.dataset.choiceColumn===column.pluginId);
        if(!cell){cell=document.createElement(header?'th':'td');cell.dataset.choiceColumn=column.pluginId;cell.className='col-plugin-choice';priority.before(cell);}

        const signature=JSON.stringify([revision,header,id,failed]);if(cell.dataset.signature===signature)continue;
        cell.dataset.signature=signature;cell.replaceChildren();
        if(header){cell.textContent=data.label;continue;}
        if(!row)continue;
        const selected=data.options.find(o=>o.id===row.selectedId);
        if(!row.canChange||failed){cell.textContent=selected?.label||'';cell.title=failed?'更新できませんでした':'';continue;}
        const select=document.createElement('select');select.setAttribute('aria-label',data.label);select.title=selected?.label||'';
        for(const option of data.options){const item=document.createElement('option');item.value=option.id;item.textContent=option.label;item.disabled=!option.enabled;select.append(item);}
        select.value=row.selectedId;
        select.addEventListener('change',async()=>{
          select.disabled=true;
          try{
            const response=await fetch('/api/reservation-choices/'+encodeURIComponent(column.pluginId),{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({reservationId:id,selectedId:select.value,token:row.token})});
            const result=await response.json();if(!response.ok||!result.succeeded)throw new Error(result.message||'選択を変更できませんでした。');
            if(typeof reloadReservationRowsOnly==='function')await reloadReservationRowsOnly(true);
          }catch(error){if(typeof showToast==='function')showToast(error.message||'選択を変更できませんでした。',3200,'error');}
          finally{select.value=row.selectedId;select.disabled=false;await refresh();}
        });cell.append(select);
      }
    }
  }
  function schedule(){if(queued)return;queued=true;requestAnimationFrame(()=>{queued=false;mount();});}
  async function refresh(){
    if(flight)return flight;
    flight=(async()=>{try{
      const response=await fetch('/api/reservation-choices',{cache:'no-store'});if(!response.ok)throw new Error();
      const next=await response.json();if(!Array.isArray(next))throw new Error();const signature=JSON.stringify(next);
      if(signature!==lastSignature||failed){columns=next;lastSignature=signature;failed=false;revision++;}
    }catch{if(!failed){failed=true;revision++;}}finally{mount();}})().finally(()=>{flight=null;});return flight;
  }
  document.addEventListener('tvair-reservations-published',refresh);
  document.addEventListener('DOMContentLoaded',()=>{const host=table();if(host)new MutationObserver(schedule).observe(host,{childList:true,subtree:true});refresh();});
})();
