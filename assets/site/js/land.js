// Orthographic Earth centred on 52°E, 18°N. The camera tracks Moscow.
function unit([lon,lat]){
 const a=(lon-52)*Math.PI/180,b=lat*Math.PI/180;
 return [Math.cos(b)*Math.sin(a),Math.cos(b)*Math.cos(a)*.309017-Math.sin(b)*.951057,Math.sin(b)*.309017+Math.cos(b)*Math.cos(a)*.951057];
}
function routesFor(canvas){
 const cities=[[-.1,51.5],[2.35,48.85],[13.4,52.52],[18.07,59.33],[24.94,60.17],[30.32,59.94],[37.62,55.75],[49.1,55.8],[60.6,56.84],[82.92,55],[92.87,56],[104.3,52.3],[116.4,39.9],[139.7,35.7],[126.97,37.56],[69.24,41.3],[28.97,41],[8.54,47.37],[76.93,43.23],[106.9,47.92],[131.9,43.1],[23.7,38],[55.3,25.2],[21,52.23],[44.8,41.7],[12.5,41.9],[-3.7,40.4],[31.24,30.04],[46.7,24.7],[77.2,28.6],[72.88,19.08],[51.4,35.7],[39.2,21.5],[67,24.86],[88.36,22.57],[-17.45,14.7],[3.38,6.5],[31.2,-29.9],[18.42,-33.9],[36.8,-1.29],[103.8,1.35],[100.5,13.75],[106.8,-6.2],[80.27,13.08],[121,14.6],[-7.6,33.57],[38.75,9.03],[13.2,-8.8],[90,23.8]];
 const links=[[0,3],[1,6],[4,6],[6,9],[7,8],[8,9],[9,10],[10,11],[11,20],[12,13],[19,14],[9,19],[7,15],[15,18],[6,24],[6,16],[16,17],[3,23],[23,7],[8,18],[11,12],[0,26],[21,24],[2,5],[9,20],[5,8],[3,6],[13,20],[16,25],[19,20],[16,27],[27,32],[24,31],[31,22],[22,28],[28,32],[15,29],[29,30],[22,33],[33,30],[29,34],[26,45],[45,35],[35,36],[36,47],[47,38],[38,37],[37,39],[39,46],[46,27],[46,22],[39,43],[22,43],[30,43],[43,40],[40,42],[41,44],[40,41],[41,34],[12,41],[34,48],[12,44],[27,36],[36,39],[16,45]];
 const hubs=cities.map(unit);
 const times=hubs.map(()=>Infinity);times[6]=0;
 const queue=[6];
 for(const hub of queue)for(const [a,b] of links){
  if(a!==hub&&b!==hub)continue;
  const next=a===hub?b:a;
  if(isFinite(times[next]))continue;
  times[next]=times[hub]+.29;
  queue.push(next);
 }
 const c=canvas.getContext('2d'),base=document.createElement('canvas'),b=base.getContext('2d');
 let r,done=false;
 const routes=links.map(([a,b],i)=>{
  if(times[b]<times[a])[a,b]=[b,a];
  const u=hubs[a],v=hubs[b];
  const height=Math.hypot(u[0]-v[0],u[1]-v[1],u[2]-v[2])*(.15+.17*Math.sin(i*7)**2);
  const pts=Array.from({length:45},(_,j)=>{
   const t=j/44,x=u[0]+(v[0]-u[0])*t,y=u[1]+(v[1]-u[1])*t,z=u[2]+(v[2]-u[2])*t;
   const h=(1+4*t*(1-t)*height)/Math.hypot(x,y,z);
   return [x*h,y*h];
  });
  return {pts,start:times[a],duration:1.7+(i%7)*.22,i};
 });
 function line(ctx,pts,end){
  ctx.beginPath();ctx.moveTo(...pts[0]);
  for(let i=1;i<=end;i++)ctx.lineTo(...pts[i]);
  ctx.stroke();
 }
 function draw(ctx,t){
  for(const {pts,start,i} of routes){
   if(t<=start)continue;
   ctx.lineWidth=(i%4===0?1.3:.85)/r;
   ctx.strokeStyle=i%3===0?'#ffd6a9ad':'#ff94798c';
   line(ctx,pts,Math.min(44,Math.ceil((t-start)*44/.29)));
  }
  hubs.forEach(([x,y],i)=>{
   if(t<times[i])return;
   ctx.fillStyle='#ff705435';ctx.beginPath();ctx.arc(x,y,(i===6?11:5)/r,0,7);ctx.fill();
   ctx.fillStyle='#fff2dc';ctx.beginPath();ctx.arc(x,y,(i===6?3:1.7)/r,0,7);ctx.fill();
  });
 }
 function size(radius){
  r=radius;
  const n=Math.round(r*2.4*Math.min(devicePixelRatio,2));
  for(const ctx of [c,b]){
   ctx.canvas.width=ctx.canvas.height=n;
   ctx.setTransform(n/2.4,0,0,n/2.4,n/2,n/2);
  }
  draw(b,10);done=false;
 }
 function paint(t){
  if(t<0&&done)return;
  c.clearRect(-1.2,-1.2,2.4,2.4);
  done=t<0;
  if(t<0)return;
  if(t>2.7)c.drawImage(base,-1.2,-1.2,2.4,2.4);
  else draw(c,t);
  for(const {pts,start,duration,i} of routes){
   if(t<start)continue;
   const dt=t-start;
   const f=dt<.29?dt/.29:((dt-.29)/duration)%1;
   if(dt>.29&&i%3!==0)continue;
   const k=f*44,j=Math.floor(k),p=pts[j],q=pts[j+1]||p;
   const x=p[0]+(q[0]-p[0])*(k-j),y=p[1]+(q[1]-p[1])*(k-j);
   c.fillStyle='#ff955e48';c.beginPath();c.arc(x,y,3.8/r,0,7);c.fill();
   c.fillStyle='#fff';c.beginPath();c.arc(x,y,1.5/r,0,7);c.fill();
  }
 }
 return {paint,size,origin:hubs[6]};
}
