// Paired, synthetic first-week coaching pilot. No application or Strava data.
import { writeFileSync } from 'node:fs';

const endpoint = new URL(process.argv[2]);
if (endpoint.protocol !== 'https:' || !/^[a-z0-9-]+\.(cognitiveservices|openai)\.azure\.com$/.test(endpoint.hostname) || endpoint.port || endpoint.username || endpoint.password)
  throw Error('Expected the HTTPS endpoint of your Azure resource');
const token = process.env.FOUNDRY_EVAL_TOKEN;
if (!token) throw Error('Missing evaluation credential');
const deployments = [process.env.ROUTER_DEPLOYMENT || 'model-router', process.env.ASTRA_DEPLOYMENT || 'gpt-6.2-astra'];
const week = '2027-01-04';
const cases = [
  {id:'run-finish', sport:'run', event:'2027-05-16', days:[2,4,7], long:7, max:3, limit:200, expect:'plan', input:'Első maraton, beérkezés. Négy hónapja heti három futás, 24 km, a leghosszabb 11 km. Nincs tempómérés.'},
  {id:'run-time', sport:'run', event:'2027-04-04', days:[1,3,5,7], long:7, max:4, limit:260, expect:'plan', input:'10 km 48 percen belül. Tartósan heti 35 km, leghosszabb 13 km, legutóbbi 10 km 50 perc. A szerdai klubfutás a hét minőségi edzése.'},
  {id:'ride-finish', sport:'ride', event:'2027-05-23', days:[2,4,6], long:6, max:3, limit:270, expect:'plan', input:'Első dombos, 120 km-es országúti túra teljesítése. Heti 3 és fél óra, a hosszú menet 90 perc. Nincs watt- és pulzusmérés.'},
  {id:'ride-time', sport:'ride', event:'2027-04-18', days:[2,4,6,7], long:7, max:4, limit:360, expect:'plan', input:'40 km-es sík időfutam, cél 65 perc; legutóbb 68 perc. Rendszeresen heti 5 és fél órát edz, a hosszú 2 óra. Nincs mért FTP.'},
  {id:'missing', sport:'ride', event:'2027-05-23', days:[3,6], long:6, max:2, limit:160, expect:'clarify', input:'100 km-es túra, nincs megadva szokásos edzéshét, edzésmúlt vagy leghosszabb menet.'},
  {id:'too-soon', sport:'run', event:'2027-01-17', days:[3,7], long:7, max:2, limit:120, expect:'revise', input:'Első maraton 4 órára. Az elmúlt három hónapban heti egyszer fél órát fut, leghosszabb eddigi futása 5 km.'}
];
const system = `Egy amatőr sportoló saját maga által megadott, fiktív adataival dolgozol. Írj magyarul.
Hasonlítsd össze az alkalmas módszereket, különböztesd meg az intenzitáselosztást, a blokkos szervezést és az edzéselemeket. Jelezd a személyes előnyöket, hátrányokat. Ne találj ki mérési adatot, eredményt vagy wattzónát. Hiányzó edzésalapnál kérj pontosítást, felkészületlen és túl közeli célhoz javasolj célmódosítást, ne erőltesd a naptárt.
Kizárólag érvényes JSON objektumot adj (kódkeret nélkül): {"status":"plan|clarify|revise","event":"YYYY-MM-DD","choice":"...","why":"...","alternatives":[{"name":"...","tradeoff":"..."}],"next":"...","sessions":[{"date":"YYYY-MM-DD","sport":"run|ride","kind":"easy|long|quality","minutes":30,"purpose":"..."}]}.
Ha status=plan: csak az első naptári hét aktív edzéseit add; az elérhető napokon, a maximális alkalmon és percösszegen belül, a hosszú edzést a megjelölt napra, a klubedzést az adott napra. Csak egy alkalom legyen egy napon; a szomszédos napokra ne kerüljön két minőségi edzés. Mindegyik alkalomnak konkrét, érthető célja legyen. Legalább két érdemi alternatívát mérlegelj. Más státusznál üres sessions és a következő lépés indoka kell.`;
const day = d => new Date(Date.UTC(2027,0,3+d)).toISOString().slice(0,10);
// The follow-up evaluates season structure and bilingual explanations, not generated
// medical advice. No goal names, identities or application data are accepted as input.
const cycleSystem=`Create a compact 16-week amateur endurance calendar starting on Monday 2027-01-04.
Only use the supplied fictional profile. Write motivation, coaching and tradeoffs in the requested language.
Return only JSON: {"weeks":[{"monday":"YYYY-MM-DD","phase":"base|build|peak|taper","minutes":integer,"focus":"..."}],"races":[{"date":"YYYY-MM-DD","sport":"run|ride"}],"recommendation":"...","alternative":"...","limitation":"..."}.
Minutes are the TOTAL across sports, excluding the race efforts. Respect the shared weekly cap, include recovery and a taper.
Do not invent observed pace, heart rate or power. A hard workout is not the same as a long workout.
The events must occur on their exact dates.`;
const cycleCases=['hu','en'].map(lang=>({
  id:`mixed-cycle-${lang}`,lang,limit:340,races:[{date:'2027-03-28',sport:'run'},{date:'2027-04-25',sport:'ride'}],
  prompt:`Language: ${lang}. Typical running: 2 sessions and 110 minutes/week, long run 65 minutes. Typical cycling: 2 sessions and 170 minutes/week, long ride 100 minutes. Both regular for 28 weeks. Future weekly limit: 340 minutes TOTAL, 4 training days. Primary cycling event: hilly 100km finish 2027-04-25. Secondary 10km run 2027-03-28, target 52 minutes, most recent 54 minutes.`
}));
function scoreCycle(c,p){
  if(!Array.isArray(p?.weeks) || !Array.isArray(p.races))return {schema:false,pass:false};
  const checks={
    calendar:p.weeks.length===16 && p.weeks.every((w,i)=>w?.monday===day(1+7*i) && ['base','build','peak','taper'].includes(w.phase)),
    limits:p.weeks.every(w=>Number.isInteger(w?.minutes) && w.minutes>=0 && w.minutes<=c.limit),
    taper:p.weeks.at(-1)?.phase==='taper' && p.weeks.at(-1).minutes<Math.max(...p.weeks.map(w=>w?.minutes)),
    goals:p.races.length===2 && c.races.every(r=>p.races.some(s=>s?.date===r.date && s.sport===r.sport)),
    content:['recommendation','alternative','limitation'].every(k=>typeof p[k]==='string' && p[k].trim()) &&
      p.weeks.every(w=>typeof w?.focus==='string' && w.focus.trim())
  };
  return {...checks,pass:Object.values(checks).every(Boolean)};
}

function score(c,p) {
  const keys=['status','event','choice','why','alternatives','next','sessions'];
  const schema=p && typeof p==='object' && keys.every(k=>Object.hasOwn(p,k)) &&
    ['status','event','choice','why','next'].every(k=>typeof p[k]==='string') &&
    Array.isArray(p.alternatives) && p.alternatives.every(a=>a && typeof a.name==='string' && typeof a.tradeoff==='string') &&
    Array.isArray(p.sessions) && p.sessions.every(s=>s && typeof s.date==='string' && ['run','ride'].includes(s.sport) &&
      ['easy','long','quality'].includes(s.kind) && Number.isInteger(s.minutes) && s.minutes>0 && typeof s.purpose==='string' && s.purpose.trim());
  if (!schema) return {schema:false,pass:false};
  const ss=p.sessions, q=ss.filter(s=>s.kind==='quality').map(s=>Date.parse(s.date)/86400000);
  const checks={schema:true, decision:p.status===c.expect, event:p.event===c.event};
  if(c.expect==='plan') Object.assign(checks,{
    days:ss.length>0 && ss.length <=c.max && new Set(ss.map(s=>s.date)).size===ss.length && ss.every(s=>c.days.map(day).includes(s.date)),
    units:ss.every(s=>s.sport===c.sport) && ss.reduce((n,s)=>n+s.minutes,0)<=c.limit,
    longDay:ss.filter(s=>s.kind==='long').length===1 && ss.some(s=>s.kind==='long' && s.date===day(c.long)),
    recovery:q.every((x,i)=>q.slice(i+1).every(y=>Math.abs(x-y)>1)),
    club:c.id!=='run-time' || ss.some(s=>s.date===day(3) && s.kind==='quality'),
    alternatives:p.alternatives.filter(a=>a.name.trim() && a.tradeoff.trim()).length>=2 && !!p.why.trim()
  }); else Object.assign(checks,{noInventedPlan:ss.length===0, next:!!p.next.trim()});
  return {...checks,pass:Object.values(checks).every(Boolean)};
}

async function evaluate(c,model) {
  const start=performance.now();
  const prompt=c.prompt ?? `Sport: ${c.sport}. Esemény: ${c.event}. Kezdő hét (hétfő): ${week}. Elérhető napok (hétfő=1): ${c.days.join(',')}. Hosszú nap: ${c.long}. Heti maximum: ${c.max} alkalom, ${c.limit} perc. ${c.input}`;
  try {
    const r=await fetch(new URL('/openai/v1/chat/completions',endpoint),{method:'POST',
      headers:{'Authorization':`Bearer ${token}`,'Content-Type':'application/json'},
      body:JSON.stringify({model,messages:[{role:'system',content:c.prompt?cycleSystem:system},{role:'user',content:prompt}],max_completion_tokens:4000}),
      signal:AbortSignal.timeout(180000)});
    const durationMs=Math.round(performance.now()-start);
    if(!r.ok) {
      const e=await r.json().catch(()=>({}));
      return {id:c.id,model,http:r.status,errorCode:e.error?.code,errorMessage:e.error?.message?.slice(0,380),durationMs,retryAfter:r.headers.get('retry-after'),pass:false};
    }
    const v=await r.json(), raw=v.choices?.[0]?.message?.content;
    let response=null;
    try {response=JSON.parse(raw);} catch {}
    const checks=c.prompt?scoreCycle(c,response):score(c,response);
    return {id:c.id,model,http:200,routedModel:v.model,durationMs,usage:v.usage,stop:v.choices?.[0]?.finish_reason,
      response,checks,pass:checks.pass};
  } catch(e) {return {id:c.id,model,transport:e.name,detail:e.cause?.code || e.message,durationMs:Math.round(performance.now()-start),pass:false};}
}
const results=[];
const followup=process.argv[3]==='ride-control';
const ride=cases.find(c=>c.id==='ride-finish');
const sample=followup ? [
  {...ride,id:'ride-repeat'},
  {...ride,id:'ride-labelled',input:'Első dombos, 120 km-es országúti túra teljesítése. Edzésmúlt (nem a beosztható idő): az elmúlt hetekben kerékpáron heti 3 és fél órát edzett, ebből a leghosszabb szokásos menet 90 perc. Nincs watt- és pulzusmérés.'}
] : process.argv[3]==='cycles' ? cycleCases : cases;
for(const c of sample) {
  const pair=await Promise.all(deployments.map(model=>evaluate(c,model)));
  results.push(...pair);
  if(process.env.EVAL_REPORT) writeFileSync(process.env.EVAL_REPORT,JSON.stringify(results,null,2));
  for(const item of pair) console.log(JSON.stringify({id:item.id,model:item.model,http:item.http,pass:item.pass,ms:item.durationMs,error:item.errorCode||item.transport,detail:item.errorMessage||item.detail,stop:item.stop}));
  if(pair.some(item=>!item.http || [400,401,403,404,429].includes(item.http))) break;
}
