"""Bounded glyph-component evidence for display lettering."""
import cv2
import numpy as np

from ownership import squared_distance

MAX_PIXELS = 2_000_000


def common_colours(seed):
    """The six most frequent colours of a crop in steps of 16, the most frequent first."""
    # Counts packed triples: the rows, order and counts of np.unique(axis=0), ~20x faster.
    counts=np.bincount((seed[::2,::2]//16).reshape(-1,3) @ np.array([256,16,1],np.uint16))
    kinds=np.flatnonzero(counts)
    return [[int(level)*16+7 for level in np.unravel_index(kind,(16,16,16))]
            for kind in kinds[np.argsort(counts[kinds])[-6:][::-1]]]


def sibling_boxes(image, regions, check=lambda: None):
    """Look one source-row span away for undetected lettering in the same measured family."""
    from cleaning import intersect
    additions=[];budget=MAX_PIXELS
    boxes=[tuple(r[k] for k in ('x','y','width','height')) for r in regions]
    for x,y,w,h in tuple(boxes):
        check()
        if w<4*h or h<12 or w*h>budget:continue
        seed=image[y:y+h,x:x+w]
        candidates=[colour for colour in common_colours(seed) if max(colour)-min(colour)>=64]
        for colour in candidates:
            family=recover(image,(x,y,w,h),(x,y,w,h),h,colour,None,check)
            if family is None:continue
            rx,ry,rw,rh=intersect((x-h,y-w-h,w+2*h,3*h+2*w),image.shape[1],image.shape[0])
            if rw*rh>budget:break
            budget-=rw*rh
            lab=cv2.cvtColor(image[ry:ry+rh,rx:rx+rw].astype(np.float32)/255,cv2.COLOR_BGR2LAB)
            target=cv2.cvtColor(np.float32([[family['fill']]])/255,cv2.COLOR_BGR2LAB)[0,0]
            plane=colour_hysteresis(np.sqrt(squared_distance(lab,target)))
            _,labels,stats,_=cv2.connectedComponentsWithStats(plane,8)
            rows=[]
            for label,(a,b,c,d,area) in sorted(enumerate(stats[1:],1),key=lambda item:item[1][1]+item[1][3]/2):
                if not h/1.8<=d<=h*1.8 or not h/12<=c<=h*1.8:continue
                lo,hi=stroke_interval(labels[b:b+d,a:a+c]==label,h)
                if lo>family['stroke'][1]+2/h or hi<family['stroke'][0]-2/h:continue
                if not rows or b+d/2-np.mean([p[1]+p[3]/2 for p in rows[-1]])>.6*h:rows.append([])
                rows[-1].append((int(a),int(b),int(c),int(d)))
            for row in rows:
                if len(row)<2:continue
                a=min(p[0] for p in row)+rx;b=min(p[1] for p in row)+ry
                c=max(p[0]+p[2] for p in row)+rx-a;d=max(p[1]+p[3] for p in row)+ry-b
                if c<3*h or any(a<u+s and u<a+c and b<v+t and v<b+d for u,v,s,t in boxes):continue
                proposed=intersect((a-2*h,b,c+4*h,d),image.shape[1],image.shape[0])
                recovered=recover(image,proposed,proposed,h,family['fill'],None,check)
                if recovered is None:continue
                box=tuple(recovered['bounds'])
                def owned_overlap(other):
                    u,v,s,t=other;left=max(box[0],u);top=max(box[1],v)
                    right=min(box[0]+box[2],u+s);bottom=min(box[1]+box[3],v+t)
                    return right>left and bottom>top and np.any(recovered['labels'][top-box[1]:bottom-box[1],left-box[0]:right-box[0]])
                if any(owned_overlap(other) for other in boxes):continue
                additions.append(dict(zip(('x','y','width','height'),box),vertical=False))
                boxes.append(box)
                if len(additions)>=4:return additions
            break
    return additions


def erase_quality(image, proposal, patch):
    """Conservative local stationarity check; geometry separately proves unchanged pixels outside glyphs."""
    x,y,w,h=proposal.box
    reach=max(2,int(np.sqrt(max(1,np.count_nonzero(proposal.hole)))/20))
    left,top=max(0,x-reach),max(0,y-reach)
    right,bottom=min(image.shape[1],x+w+reach),min(image.shape[0],y+h+reach)
    original=image[top:bottom,left:right]
    after=original.copy();after[y-top:y-top+h,x-left:x-left+w]=patch
    mask=np.zeros(original.shape[:2],np.uint8)
    mask[y-top:y-top+h,x-left:x-left+w]=np.uint8(proposal.hole>0)
    inside=mask!=0
    ring=(cv2.dilate(mask,cv2.getStructuringElement(cv2.MORPH_ELLIPSE,(2*reach+1,2*reach+1)))!=0)&~inside
    if min(np.count_nonzero(inside),np.count_nonzero(ring))<30:return dict(accepted=False,reason='support')
    lab=cv2.cvtColor(after.astype(np.float32)/255,cv2.COLOR_BGR2LAB)
    modes,counts=np.unique(original[inside]//16,axis=0,return_counts=True)
    residue=0.
    for mode in modes[np.argsort(counts)[-3:]]:
        colour=cv2.cvtColor(np.float32([[mode*16+7]])/255,cv2.COLOR_BGR2LAB)[0,0]
        same=np.linalg.norm(lab-colour,axis=2)<=10
        residue=max(residue,float(same[inside].mean()-same[ring].mean()))
    gradient=np.abs(cv2.Laplacian(cv2.cvtColor(after,cv2.COLOR_BGR2GRAY).astype(np.float32),cv2.CV_32F))
    texture=abs(float(np.log((gradient[inside].mean()+1)/(gradient[ring].mean()+1))))
    colour=float(np.linalg.norm(np.median(lab[inside],axis=0)-np.median(lab[ring],axis=0)))
    # Existing erase controls: reject excess source-colour support and changed texture/colour distributions.
    reason='residue' if residue>.05 else 'texture' if texture>np.log(1.5) else 'colour' if colour>10 else None
    return dict(accepted=reason is None,reason=reason,residue=residue,texture=texture,colour=colour)


def colour_hysteresis(distance, strict=10.0):
    count, labels = cv2.connectedComponents(np.uint8(distance <= strict * 2), 8)
    seeded = np.zeros(count, bool)
    seeded[np.unique(labels[distance <= strict])] = True
    seeded[0] = False
    return np.uint8(seeded[labels])


def stroke_interval(mask, glyph_height):
    distance = cv2.distanceTransform(np.pad(np.uint8(mask), 1), cv2.DIST_L2, cv2.DIST_MASK_PRECISE)[1:-1, 1:-1]
    ridge = (distance > 0) & (distance >= cv2.dilate(distance, np.ones((3, 3), np.uint8)))
    return np.quantile(2 * distance[ridge] / glyph_height, [.1, .9]) if ridge.any() else np.array([0., 0.])


def component_splits(mask, vertical):
    """Expand both overlapping crop edges to whole connected-component bounds."""
    _, _, stats, _ = cv2.connectedComponentsWithStats(np.uint8(mask != 0), 8)
    length = mask.shape[0 if vertical else 1]
    first, second = length // 2 + max(1, length // 10), length // 2 - max(1, length // 10)
    intervals = [(int(row[1 if vertical else 0]), int(row[3 if vertical else 2])) for row in stats[1:]]
    for _ in range(len(intervals)):
        before = first, second
        for start, size in intervals:
            if start < first < start + size: first = start + size
            if start < second < start + size: second = start
        if before == (first, second): break
    return (first, second) if 0 < second < first < length else None


def recover(image, box, extent, glyph_height, colour, stroke, check=lambda: None, diagnostics=None):
    """Return candidate core/rim/accent pixels, or abstain; never use detector support as ownership."""
    from cleaning import intersect
    x,y,w,h = map(int, box)
    ex,ey,ew,eh = map(int, extent)
    if min(w,h,glyph_height) <= 0 or not np.isfinite(glyph_height): return None
    vertical = h > w
    # One glyph of transverse context and two at each reading end bound missing continuations.
    left,top = min(x,ex),min(y,ey)
    right,bottom = max(x+w,ex+ew),max(y+h,ey+eh)
    mx,my = (glyph_height,2*glyph_height) if vertical else (2*glyph_height,glyph_height)
    roi = intersect((left-mx,top-my,right-left+2*mx,bottom-top+2*my),image.shape[1],image.shape[0])
    rx,ry,rw,rh = roi
    if rw*rh > MAX_PIXELS: return None
    pixels = image[ry:ry+rh,rx:rx+rw]
    lab = cv2.cvtColor(pixels.astype(np.float32)/255,cv2.COLOR_BGR2LAB)
    chromatic = max(colour)-min(colour) >= 64
    extended = chromatic and stroke is None
    colours = [list(colour)]
    if not chromatic or extended:
        modes = common_colours(image[y:y+h,x:x+w])
        colours = colours + modes if extended else modes
    palettes = []
    for value in colours:
        check()
        target = cv2.cvtColor(np.float32([[value]])/255,cv2.COLOR_BGR2LAB)[0,0]
        # Same Euclidean Lab distance used by the existing colour/group comparison.
        plane = colour_hysteresis(np.sqrt(squared_distance(lab,target)))
        count,labels,stats,_ = cv2.connectedComponentsWithStats(plane,8)
        if count > 8192: return None
        pieces = []
        for label,(cx,cy,cw,ch,area) in enumerate(stats[1:],1):
            if area < 3 or cx == 0 or cy == 0 or cx+cw == rw or cy+ch == rh: continue
            if cw > glyph_height*1.8 or ch > glyph_height*1.8: continue
            transverse = abs(cx+rx+cw/2-x-w/2) if vertical else abs(cy+ry+ch/2-y-h/2)
            if transverse > glyph_height*(.5 if extended and value!=list(colour) else .8): continue
            major = ch >= glyph_height/1.8 and cw >= glyph_height/12
            if extended and not major:
                across_start,across_end=(cx+rx,cx+rx+cw) if vertical else (cy+ry,cy+ry+ch)
                start,end=(x,x+w) if vertical else (y,y+h)
                if across_start<start-glyph_height/12 or across_end>end+glyph_height/12:continue
            pieces.append(dict(label=label,box=(int(cx),int(cy),int(cw),int(ch)),major=major))
        if extended:
            # Detached strokes at a glyph cell's centre still establish its full scale.
            groups=[]
            local_height=float(np.median([p['box'][3] for p in pieces if p['major']])) if any(p['major'] for p in pieces) else glyph_height
            def along(p):
                a,b,c,d=p['box'];return b+d/2 if vertical else a+c/2
            for p in sorted(pieces,key=along):
                if not groups or along(p)-np.mean([along(q) for q in groups[-1]])>.6*local_height:groups.append([])
                groups[-1].append(p)
            merged=np.zeros_like(labels);combined=[]
            for number,group in enumerate(groups,1):
                a=min(p['box'][0] for p in group);b=min(p['box'][1] for p in group)
                c=max(p['box'][0]+p['box'][2] for p in group)-a;d=max(p['box'][1]+p['box'][3] for p in group)-b
                if c>glyph_height*1.8 or d>glyph_height*1.8:continue
                bit=np.isin(labels[b:b+d,a:a+c],[p['label'] for p in group])
                merged[b:b+d,a:a+c][bit]=number
                combined.append(dict(label=number,box=(a,b,c,d),major=d>=local_height/1.8 and c>=local_height/12))
            labels,pieces=merged,combined
        palettes.append((value,labels,pieces))
        # Accent colours cannot establish a missing primary stroke interval.
        if chromatic and stroke is None and len(palettes) == 1:
            if sum(p['major'] and x-rx <= p['box'][0] < x-rx+w for p in pieces) < 2:
                return None
        # Measured last: most calls end above, and merged parts are never looked at one by one.
        for p in pieces:
            a,b,c,d = p['box']
            bit = labels[b:b+d,a:a+c] == p['label']
            area = int(bit.sum())
            padded = np.pad(bit,1)
            perimeter = np.count_nonzero(padded[1:] != padded[:-1]) + np.count_nonzero(padded[:,1:] != padded[:,:-1])
            p.update(area=area,stroke=stroke_interval(bit,glyph_height),proxy=2*area/max(1,perimeter)/d)
    if diagnostics is not None:
        diagnostics['paletteCounts']=[dict(colour=c,boxes=[p['box'] for p in ps],major=[bool(p['major']) for p in ps]) for c,_,ps in palettes]
    if chromatic:
        main = palettes[0]
        if stroke is not None:
            low,high = stroke
        else:
            intervals=[p['stroke'] for p in main[2] if p['major'] and x-rx<=p['box'][0]<x-rx+w]
            if len(intervals)<2:return None
            low,high=np.median(intervals,axis=0)
    else:
        # A core is thicker than its enclosing rim; large paper/art components were rejected above.
        eligible = [(np.median([p['proxy'] for p in pieces if p['major']]),value,labels,pieces)
                    for value,labels,pieces in palettes if sum(p['major'] for p in pieces)>=2]
        if not eligible: return None
        _,value,labels,pieces = max(eligible,key=lambda item:item[0])
        main = value,labels,pieces
        intervals = [p['proxy'] for p in pieces if p['major'] and x-rx <= p['box'][0] < x-rx+w]
        if len(intervals)<2: return None
        low,high = np.quantile(intervals,[.25,.75])
    slack = 2/glyph_height
    def compatible(piece):
        return (piece['proxy'] <= high*1.8+slack
                and piece['stroke'][0] <= high+slack and piece['stroke'][1] >= max(0,low-slack))
    def clear_boundary(piece, plane):
        a,b,c,d=piece['box'];a0=max(0,a-3);b0=max(0,b-3);a1=min(rw,a+c+3);b1=min(rh,b+d+3)
        bit=np.uint8(plane[b0:b1,a0:a1]==piece['label'])
        ring=(cv2.dilate(bit,np.ones((7,7),np.uint8))!=0)&(cv2.dilate(bit,np.ones((3,3),np.uint8))==0)
        ground=lab[b0:b1,a0:a1,0][ring]
        return len(ground)>0 and max(np.mean(ground>=80),np.mean(ground<=20))>=.7
    def boundary_colour(piece,plane):
        a,b,c,d=piece['box'];a0=max(0,a-3);b0=max(0,b-3);a1=min(rw,a+c+3);b1=min(rh,b+d+3)
        bit=np.uint8(plane[b0:b1,a0:a1]==piece['label'])
        ring=(cv2.dilate(bit,np.ones((7,7),np.uint8))!=0)&(cv2.dilate(bit,np.ones((3,3),np.uint8))==0)
        return lab[b0:b1,a0:a1][ring]
    if diagnostics is not None:
        diagnostics.update(roi=roi,main=main[0],interval=[float(low),float(high)],palettes=[dict(colour=c,
            components=[dict(box=p['box'],area=p['area'],stroke=p['stroke'].tolist(),proxy=p['proxy'],major=bool(p['major']),
                             compatible=bool(compatible(p))) for p in ps]) for c,_,ps in palettes])
    value,labels,pieces = main
    major = [p for p in pieces if p['major'] and compatible(p) and (chromatic or clear_boundary(p,labels))]
    # Seed only inside the detected line; grow by aligned, glyph-scale continuations.
    selected = [p for p in major if p['box'][0]+p['box'][2] > x-rx and p['box'][0] < x-rx+w
                and p['box'][1]+p['box'][3] > y-ry and p['box'][1] < y-ry+h]
    for _ in range(len(major)):
        additions = []
        for p in major:
            if any(p is q for q in selected): continue
            a,b,c,d = p['box']
            for q in selected:
                u,v,s,t = q['box']
                aligned = a<u+s and u<a+c if vertical else b<v+t and v<b+d
                gap = max(b,v)-min(b+d,v+t) if vertical else max(a,u)-min(a+c,u+s)
                if aligned and gap <= 2*glyph_height: additions.append(p);break
        if not additions: break
        selected.extend(additions)
    if len(selected)<2: return None
    core = np.zeros((rh,rw),np.uint8)
    for p in selected: core[labels==p['label']]=1
    for p in pieces:
        if (p['major'] or p['proxy']*p['box'][3]/glyph_height > high+slack
                or p['stroke'][0] > high*1.8+slack or p['stroke'][1] < low/1.8-slack
                or not chromatic and not clear_boundary(p,labels)): continue
        a,b,c,d=p['box']
        for q in selected:
            u,v,s,t=q['box']
            near = (abs(a+c/2-(x-rx+w/2))<=glyph_height/2 and abs(b+d/2-v-t/2)<=glyph_height/2) if vertical else (
                abs(a+c/2-u-s/2)<=glyph_height/2 and abs(b+d/2-(y-ry+h/2))<=glyph_height/2)
            if near:
                core[labels==p['label']]=1;break
    accent = np.zeros_like(core)
    if not chromatic or extended:
        common_ring=None
        if extended:
            rings=[boundary_colour(p,labels) for p in selected]
            if rings:
                values=np.concatenate(rings);median=np.median(values,axis=0)
                if np.mean(np.linalg.norm(values-median,axis=1)<=20)>=.7:common_ring=median
        for colour_value,other_labels,other_pieces in palettes:
            if np.linalg.norm(np.array(colour_value)-value)<32: continue
            accent_seeds=[]
            for p in other_pieces:
                a,b,c,d = p['box']
                if p['major'] and compatible(p) and x-rx<=a and a+c<=x-rx+w+glyph_height/4:
                    boundary=boundary_colour(p,other_labels) if extended else None
                    matches_ring=common_ring is not None and len(boundary)>0 and np.mean(np.linalg.norm(boundary-common_ring,axis=1)<=20)>=.7 if extended else clear_boundary(p,other_labels)
                    if matches_ring:
                        accent[other_labels==p['label']]=1;accent_seeds.append(p)
            for p in other_pieces:
                if p['major']:continue
                boundary=boundary_colour(p,other_labels) if extended else None
                if extended:
                    if common_ring is None or not len(boundary) or np.mean(np.linalg.norm(boundary-common_ring,axis=1)<=20)<.7:continue
                elif not clear_boundary(p,other_labels):continue
                a,b,c,d=p['box']
                if p['proxy']*d/glyph_height>high+slack or p['stroke'][1]<low/1.8-slack:continue
                if any(abs(a+c/2-q['box'][0]-q['box'][2]/2)<=glyph_height/2
                       and abs(b+d/2-q['box'][1]-q['box'][3]/2)<=glyph_height/2 for q in accent_seeds):
                    accent[other_labels==p['label']]=1
        accent[core!=0]=0
    ink = np.maximum(core,accent)
    rim = np.zeros_like(core)
    rim_colour = None
    if not chromatic:
        best_area = 0
        for colour_value,other_labels,other_pieces in palettes:
            if np.linalg.norm(np.array(colour_value)-value)<32:continue
            candidate = np.zeros_like(core)
            for p in other_pieces:
                if p['proxy']*p['box'][3]/glyph_height >= low/1.8:continue
                a,b,c,d=p['box']
                bit = np.uint8(other_labels[b:b+d,a:a+c]==p['label'])
                contours,_ = cv2.findContours(bit,cv2.RETR_EXTERNAL,cv2.CHAIN_APPROX_SIMPLE)
                enclosed = np.zeros_like(bit);cv2.drawContours(enclosed,contours,-1,1,-1)
                inside = ink[b:b+d,a:a+c]
                if inside.any() and np.count_nonzero(enclosed & inside) >= np.count_nonzero(inside)*.9:
                    candidate[b:b+d,a:a+c] |= bit
            area = int(candidate.sum())
            if area > best_area:rim=candidate;rim_colour=colour_value;best_area=area
        rim[ink!=0]=0
        if rim.any():
            width=float(np.median(stroke_interval(rim,glyph_height))*glyph_height)
            target=cv2.cvtColor(np.float32([[rim_colour]])/255,cv2.COLOR_BGR2LAB)[0,0]
            near=cv2.distanceTransform(1-ink,cv2.DIST_L2,cv2.DIST_MASK_PRECISE)<=width+1
            rim=np.uint8(near & (np.linalg.norm(lab-target,axis=2)<=20) & (ink==0))
    mask = np.maximum(ink,rim)
    bx,by,bw,bh = cv2.boundingRect(mask)
    if not bw or not bh:return None
    # Pixel-rounded geometry must retain an anti-alias margin in the evidence crop.
    pad=3
    bx=max(0,bx-pad);by=max(0,by-pad);bw=min(rw-bx,bw+2*pad);bh=min(rh-by,bh+2*pad)
    core=core[by:by+bh,bx:bx+bw];accent=accent[by:by+bh,bx:bx+bw];rim=rim[by:by+bh,bx:bx+bw]
    labels=np.uint8(core)+np.uint8(rim)*2+np.uint8(accent)*3
    foreground=np.median(pixels[by:by+bh,bx:bx+bw][core!=0],axis=0).tolist()
    rim_width=float(np.median(stroke_interval(rim,glyph_height))*glyph_height) if rim.any() else 0.
    return dict(bounds=[rx+bx,ry+by,bw,bh],labels=labels,core=np.maximum(core,accent),vertical=vertical,
                fill=foreground,rim= rim_colour,rimWidth=rim_width,stroke=[float(low),float(high)],
                glyphHeight=float(glyph_height))


def covers_source_span(recovered, source):
    axis = 1 if recovered['vertical'] else 0
    bounds = recovered['bounds']; margin = recovered['glyphHeight'] / 4
    return bounds[axis] <= source[axis] + margin and bounds[axis] + bounds[axis+2] >= source[axis] + source[axis+2] - margin


def read_recovered(recovered, recognizer, prepare, distance, letters, edit_distance):
    """A full read and component-aligned overlapping reads must meet the existing allowance."""
    splits=component_splits(recovered['core'],recovered['vertical'])
    if splits is None:return None
    pixels=cv2.cvtColor(255-recovered['core']*255,cv2.COLOR_GRAY2BGR)
    a,b=splits
    parts=[pixels[:a],pixels[b:]] if recovered['vertical'] else [pixels[:,:a],pixels[:,b:]]
    images=prepare([pixels,*parts]);reads=recognizer.recognize(images)
    if len(reads)!=3 or any(not isinstance(t,str) or not t.strip() for t in reads):return None
    beam,first,second=reads[0],letters(reads[1]),letters(reads[2])
    joined=[first+second[n:] for n in range(min(len(first),len(second))+1)
            if n==0 or edit_distance(first[-n:],second[:n])<=1]
    if not 2<=len(beam)<=24 or not any(distance(t,beam)<=1/8 for t in joined):return None
    score=recognizer.score_candidates(images[0],[beam])[0]
    return (beam,float(score)) if score is not None and np.isfinite(score) else None
