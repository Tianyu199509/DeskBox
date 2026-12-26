//! JS functions used as a narrow data adapter in the Boa worker. The widget is
//! parsed separately as an ES module and never shares this lexical scope.
pub(super) const BRIDGE: &str = r#"
(raw) => {
    'use strict';
    const parse=JSON.parse, encode=JSON.stringify, keys=Object.keys;
    const own=Object.hasOwn, create=Object.create, isArray=Array.isArray;
    const string=String, number=Number, fail=(msg)=>{ throw new TypeError(msg); };
    // Boa's generic sticky RegExp split retries at every UTF-16 position.
    // For the common whitespace separator, a single regex pass followed by
    // literal split gives the same edge empties and ToUint32 limit without
    // spending the worker's entire time budget on one long word.
    const proto=RegExp.prototype, split=proto[Symbol.split], replace=proto[Symbol.replace];
    const literal=String.prototype.split, exec=proto.exec, getProto=Object.getPrototypeOf;
    Object.defineProperty(proto,Symbol.split,{configurable:true,writable:true,value:function(input,limit){
        if(typeof input==="string" && input.length>=512 && !input.includes("\0") &&
          this && getProto(this)===proto && this.constructor===RegExp && this.exec===exec &&
          this.source==="\\s+" && this.flags===""){
            const separated=replace.call(/\s+/g,input,"\0");
            return literal.call(separated,"\0",limit);
        }
        return split.call(this,input,limit);
    }});
    const data=parse(raw);
    const clone=v=>v===undefined ? undefined : parse(encode(v));
    const fresh=()=>create(null);
    const safe=k=>typeof k==="string" && k!=="" && !k.startsWith("__") &&
        k!=="constructor" && k!=="prototype";
    const fields=data.inputs?.state||fresh(), external=data.inputs?.rows||fresh();
    const state=data.state||fresh(), settings=data.settings||fresh();
    const computed=data.computed||fresh(), rows=data.rows||fresh(), limits=data.limits||fresh();
    const ev=data.event||fresh(), restore=fresh();
    const freeze=Object.freeze;
    function immutable(obj){
        if(!obj||typeof obj!=="object"||Object.isFrozen(obj))return obj;
        for(const k of keys(obj))immutable(obj[k]);
        return freeze(obj);
    }
    function map(obj,mutable){
        const method=(name,fn)=>{
            if(!own(obj,name))Object.defineProperty(obj,name,{value:fn,configurable:true,enumerable:false});
        };
        const has=k=>own(obj,k)&&obj[k]!==undefined;
        method("get",(k,fallback)=>has(k)?obj[k]:fallback);
        method("has",has);
        if(mutable){
            method("set",(k,v)=>{k=string(k??"");if(!safe(k))fail("key");obj[k]=v;return v;});
            method("delete",k=>own(obj,k)&&delete obj[k]);
        }
        return mutable?obj:immutable(obj);
    }
    const env=immutable(data.env||fresh()), args=map(data.args||ev.args||fresh(),false);
    const i18n=map(data.i18n||fresh(),false), readSettings=map(clone(settings),false);
    const event=immutable({arg:string(ev.arg??""),args,value:ev.typed===true?ev.value:string(ev.value??""),
        id:string(ev.id??""),text:string(ev.text??""),kind:string(ev.kind??""),isPressed:!!ev.isPressed,
        x:ev.x??null,y:ev.y??null,normX:ev.normX??null,normY:ev.normY??null,
        fromIndex:ev.fromIndex??null,toIndex:ev.toIndex??null,item:ev.item??null,
        items:isArray(ev.items)?ev.items.slice(0,200):[],files:isArray(ev.files)?ev.files:[],drop:ev.drop??null});
    const response=immutable(data.jobResult??data.sourceData??null);
    const nowIso=env.isoDateTime||env.isoDate||"";
    const actions=[];
    let serial=data.serial||0, notice="", tone="";
    for(const k of keys(fields)){
        if(own(state,k))restore[k]=state[k];
        Object.defineProperty(state,k,{value:fields[k],enumerable:false,writable:false,configurable:false});
    }
    map(state,true);
    map(computed,true);
    function bucket(k,write=false){
        if(!safe(k))fail("collection key");
        if(own(external,k)){
            if(write)fail("read-only collection");
            return external[k];
        }
        if(!own(limits,k))fail("undeclared collection");
        if(!own(rows,k)){if(write)rows[k]=[];else return [];}
        if(write && rows[k].length>limits[k])fail("partial snapshot");
        return rows[k];
    }
    function record(input,list,originalId){
        if(!input||typeof input!=="object"||isArray(input))fail("record");
        const obj=fresh();
        if(input.fields && typeof input.fields==="object"&&!isArray(input.fields)){
            for(const field of keys(input.fields)){
                if(!safe(field))fail("record field");
                if(!["id","createdAt"].includes(field))obj[field]=clone(input.fields[field]);
            }
        }
        for(const key of keys(input)){
            if(!safe(key))fail("record field");
            if(key!=="id"&&key!=="fields")obj[key]=clone(input[key]);
        }
        let id=originalId||string(input.id??"");
        if(!id || (!originalId && list.some(item=>item.id===id))){
            do{id=string(++serial);}while(list.some(item=>item.id===id));
        }
        obj.id=id;
        if(!obj.createdAt && nowIso)obj.createdAt=env.isoDate||nowIso;
        return obj;
    }
    function put(k,v,first){
        const list=bucket(k,true);
        if(isArray(v)){
            if(v.length+list.length>limits[k])fail("collection limit");
            let added=null;
            for(let i=0;i<v.length;i++){
                const x=v[first?v.length-1-i:i];
                if(isArray(x))fail("record");
                added=put(k,x,first);
            }
            return added;
        }
        if(list.length>=limits[k])fail("collection limit");
        const item=record(v,list);
        if(first)list.unshift(item);else list.push(item);
        return clone(item);
    }
    const collections={
        get:k=>clone(bucket(k)),
        count:k=>bucket(k).length,
        add:(k,v,opts)=>put(k,v,opts?.prepend!==false),
        delete:(k,target)=>collections.remove(k,target),
        append:(k,v)=>put(k,v,false),
        prepend:(k,v)=>put(k,v,true),
        set(k,items){
            if(!isArray(items)||items.length>limits[k])fail("collection limit");
            bucket(k,true);
            const next=[];
            for(const v of items)next.push(record(v,next));
            rows[k]=next;
            return next.length;
        },
        update(k,target,patch){
            const list=bucket(k,true);
            let found=false;
            for(let i=0;i<list.length;i++){
                const item=list[i];
                const fn=typeof target==="function";
                if(fn?!target(clone(item),i):item.id!==string(target))continue;
                const change=typeof patch==="function"?patch(clone(item),i):patch;
                if(!change||typeof change!=="object"||isArray(change))fail("patch");
                list[i]=record({...item,...change},list,item.id);
                found=true;
                if(!fn)break;
            }
            return found;
        },
        remove(k,target){
            const list=bucket(k,true);
            if(typeof target==="function"){
                const before=list.length;
                rows[k]=list.filter((item,i)=>!target(clone(item),i));
                return before-rows[k].length;
            }
            const i=list.findIndex(x=>x.id===string(target));
            if(i>=0)list.splice(i,1);
            return i>=0 ? 1 : 0;
        },
        clear(k){bucket(k,true).length=0;}
    };
    function queue(a){
        if(actions.length>=16)fail("too many requests");
        actions.push(clone(a));
        return true;
    }
    const ui={
        toast(message,style){notice=string(message??"").slice(0,150);tone=string(style||"").slice(0,16);},
        notify(title,message){ui.toast([title,message].filter(Boolean).join(" · "),"info");},
        copy(text){
            if(!data.allowCopy)return false;
            return queue({type:"clipboard.copy",text:string(text)});
        },
        dispatch(action){return dispatch(action);},
        refreshSource(id){return queue({type:"source.refresh",targetId:string(id)});}
    };
    const dispatch=action=>{
        const actions=isArray(action)?action:[action];
        if(actions.length>32)fail("too many actions");
        for(const a of actions){
            if(!a||typeof a!=="object"||isArray(a))fail("action expected");
            if(["state.set","state.toggle","state.increment","settings.set"].includes(a.type)&&!safe(a.key))fail("key");
            const k=a.collection, item=a.item??a.itemFields??a.fields, id=a.targetId??a.id;
            switch(a.type){
                case "state.set":state[a.key]=a.value;break;
                case "state.toggle":state[a.key]=!state[a.key];break;
                case "state.increment":state[a.key]=number(state[a.key]||0)+number(a.value??a.delta??1);break;
                case "settings.set":settings[a.key]=a.value;break;
                case "collection.append":collections.append(k,item);break;
                case "collection.prepend":collections.prepend(k,item);break;
                case "collection.update":collections.update(k,id,item);break;
                case "collection.remove":collections.remove(k,id);break;
                case "collection.clear":collections.clear(k);break;
                case "collection.set":collections.set(k,a.items);break;
                case "toast.show":ui.toast([a.title,a.text||a.message].filter(Boolean).join(" · "),a.tone);break;
                case "clipboard.copy":ui.copy(a.text??a.value);break;
                case "source.refresh":ui.refreshSource(a.targetId??a.sourceId);break;
                // Only a bounded, visual notification. The host checks every
                // field before accepting the rest of the transaction.
                case "audio.cue":case "audio.play":case "audio.stop":
                case "audio.stopAll":case "audio.setVolume":
                case "popover.open":case "popover.close":case "popover.toggle":
                case "pomodoro.toggle":case "pomodoro.reset":case "pomodoro.extend":case "pomodoro.setPhase":
                case "pomodoro.cyclePhase":case "pomodoro.skip":case "pomodoro.sedentaryConfirm":case "pomodoro.sedentarySnooze":
                case "script.run":case "ai.run":case "job.cancel":
                case "todo.add":case "todo.update":case "todo.toggle":case "todo.remove":
                case "todo.cyclePriority":case "todo.clearCompleted":case "todo.rolloverOverdue":
                    queue(a);break;
                default:fail("unsupported capability");
            }
        }
    };
    function t(key,fallback,...values){
        const named=fallback!==null&&typeof fallback==="object"&&!isArray(fallback);
        const vars=values[0];
        const args=named?fallback:(vars!==null&&typeof vars==="object"&&!isArray(vars)?vars:values);
        const entry=own(i18n,key)&&typeof i18n[key]==="string"&&i18n[key]!==""?i18n[key]:(named?key:(fallback??key));
        // Some templates fetch the format first and interpolate later.
        return string(entry).replace(/\{([A-Za-z_]\w*|\d+)\}/g,(match,k)=>
          safe(k)&&own(args,k)?string(args[k]??""):match);
    }
    const ctx=freeze({state,settings:readSettings,computed,env,args,i18n,nowIso,
        arg:data.arg,item:event.item,event,sources:immutable(data.sources||fresh()),t,ui:freeze(ui),
        collections:freeze(collections),dispatch,response,locale:env.locale||"",
        sys:env.sys||freeze(fresh()),weather:env.weather||freeze(fresh()),device:env.device||freeze(fresh())});
    return {
        ctx,event,jobResult:data.jobResult,sourceData:response,
        finish(){
            const result=fresh(), local=fresh();
            for(const key of keys(state))if(!own(fields,key))local[key]=state[key];
            for(const key of keys(restore))local[key]=restore[key];
            result.state=local;result.settings=settings;result.rows=rows;
            result.computed=computed;result.serial=serial;result.notice=notice;
            result.actions=actions;result.tone=tone;
            return encode(result);
        }
    };
}
"#;
