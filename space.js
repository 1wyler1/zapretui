// The existing hero clock drives visibility and scheduling, not individual particles.
function createSpace(layer) {
 const random=(a,b)=>a+(b-a)*Math.random();
 const motions=[];
 let running=false, next=0, width=0, height=0;
 const meteors=new Map();
 function drift(el,frames,duration){
  const animation=el.animate(frames,{duration,iterations:Infinity,direction:'alternate',easing:'ease-in-out'});
  animation.pause();
  animation.currentTime=random(0,duration*2);
  motions.push(animation);
 }
 function resize(w,h){
  if(w===width && h===height)return;
  width=w;height=h;
  for(const [el,a] of meteors){a.cancel();el.remove()}
  meteors.clear();
  if(motions.length)return;
  layer.querySelectorAll('.satellite').forEach((el,i)=>{
   const d=i?1:-1;
   drift(el,[{transform:'translate3d(-1.1vw,'+d*.9+'vh,0)'},{transform:'translate3d(1.1vw,'+d*-.9+'vh,0)'}],i?31000:49000)
  });
  const count=Math.round(Math.min(105,Math.max(28,w*h/14400)));
  const nodes=document.createDocumentFragment();
  for(let i=0;i<count;i++){
   const sparkle=i%5===0,el=document.createElement('span');
   const size=random(.65,1.9)*(sparkle?1.5:1);
   const x=random(0,100),y=random(0,100);
   const nearText=w>900?x<46&&y>24&&y<79:y>11&&y<46;
   if(nearText)continue;
   el.className=sparkle?'glint':'mote';
   el.style.cssText='left:'+x+'%;top:'+y+'%;color:'+(Math.random()<.3?'#dcd5ff':'#ffb998')+';width:'+size+'px;height:'+size+'px';
   nodes.append(el);
   const dx=sparkle?0:random(13,72),dy=sparkle?0:random(-35,8);
   drift(el,[{opacity:.08,transform:'translate3d(0,0,0)'},{opacity:random(.39,.93),transform:'translate3d('+(dx*.43)+'px,'+(dy*.5)+'px,0)'},{opacity:random(.04,.31),transform:'translate3d('+dx+'px,'+dy+'px,0)'}],sparkle?random(2600,9700):random(9700,22500))
  }
  layer.append(nodes);
 }
 function sync(on){
  if(running===on)return;
  running=on;
  for(const a of [...motions,...meteors.values()])on?a.play():a.pause();
 }
 function shoot(){
  const mobile=width<=900, upper=Math.random()<.7;
  const length=Math.min(width*.4,random(.24,.52)*height);
  const reverse=Math.random()<.23;
  const x=mobile?random(.53,.98)*width:random(.39,upper?.69:.95)*width;
  const y=height*(mobile?(upper?random(-.04,.024):random(.45,.54)):(upper?random(-.06,.08):random(.73,.82)));
  const angle=Math.PI-random(.31,.67);
  const dy=Math.min(length*Math.sin(angle),height*(mobile?.091:.174));
  const dx=(reverse?1:-1)*Math.sqrt(length*length-dy*dy);
  const tail=length*random(.18,.51);
  const el=document.createElement('span');
  el.className='meteor';
  el.style.cssText='left:'+((reverse?width-x:x)-tail)+'px;top:'+y+'px;--tail:'+tail+'px;--weight:'+random(.75,1.6)+'px;font-size:'+random(8,15)+'px;color:'+(Math.random()>.25?'#ffb684':'#ecdfff');
  const pose=(t,s,opacity)=>({offset:t,opacity,transform:'translate3d('+dx*t+'px,'+dy*t+'px,0) rotate('+Math.atan2(dy,dx)+'rad) scaleX('+s+')'});
  const bright=random(.55,1);
  layer.append(el);
  const animation=el.animate([pose(0,.01,0),pose(.22,.6,bright*.72),pose(.51,1,bright),pose(.74,.67,bright*.73),pose(1,.02,0)],{duration:random(840,1660)});
  meteors.set(el,animation);
  animation.onfinish=()=>{meteors.delete(el);el.remove()};
 }
 function tick(ms){
  if(!running)return;
  if(!next)next=ms+random(4500,6700);
  if(ms<next)return;
  shoot();
  next=ms+(Math.random()<.12?random(610,1280):random(5100,16500));
 }
 return {resize,sync,tick};
}
