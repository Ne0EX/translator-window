"""Bounded, model-free planning for source-lettering reconstruction."""
from dataclasses import dataclass
from collections import OrderedDict
import base64
import hashlib
import cv2
import numpy as np

CONTEXT = .6
VERSION = 'lama-11d30fbb3000/cleaning-v7-opaque-gap-native512'
MAX_MASK_PIXELS = 262_144
MAX_CACHED_PIXELS = 1_048_576
MAX_NATIVE_PIXELS = 4_000_000
MAX_PNG_BYTES = 2_000_000
MAX_PNG_TEXT = 4*((MAX_PNG_BYTES+2)//3)
MAX_CACHED_PNG_TEXT = 8_388_608
# Ink this far from its ground is a stroke of a drawing or of a letter; less is paper and its noise.
DRAWN_STEP = 40


class AllocationLimit(ValueError):
    """A region cannot be reconstructed within the existing patch/context budget."""


def bounded_geometry(image, box):
    height,width=image.shape[:2]
    box=intersect(box,width,height)
    context=context_box(box,width,height)
    if box[2]*box[3]>MAX_NATIVE_PIXELS or context[2]*context[3]>MAX_NATIVE_PIXELS:
        raise AllocationLimit('native-context-budget')
    return box,context


def png_header(png, shape):
    """Check decoded allocation from the PNG IHDR before calling the decoder."""
    if not isinstance(png,str) or len(png)<44 or len(png)>MAX_PNG_TEXT: return False
    try: header=base64.b64decode(png[:44],validate=True)
    except ValueError: return False
    if header[:16]!=b'\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR': return False
    width=int.from_bytes(header[16:20],'big');height=int.from_bytes(header[20:24],'big')
    return ((height,width)==shape and 0<width*height<=MAX_MASK_PIXELS
            and header[24:28]==bytes((8,0,0,0)) and header[28] in (0,1))


def intersect(box, width, height):
    x, y, w, h = map(int, box)
    left, top = max(0, x), max(0, y)
    right, bottom = min(width, x + w), min(height, y + h)
    return left, top, max(0, right-left), max(0, bottom-top)


def context_box(box, width, height):
    x, y, w, h = intersect(box, width, height)
    reach = max(32, int(max(w, h) * CONTEXT))
    return intersect((x-reach, y-reach, w+2*reach, h+2*reach), width, height)


def crop(image, box):
    x,y,w,h=box
    return image[y:y+h,x:x+w]


def digest_rows(digest, array, check=None):
    for index,row in enumerate(array):
        if check is not None and index % 32 == 0: check()
        digest.update(memoryview(np.ascontiguousarray(row)))


def context_digest(image, box, check=None):
    digest=hashlib.sha256()
    digest_rows(digest,crop(image,box),check)
    return digest.hexdigest()


def protection(box, protected):
    x,y,w,h=box
    output=np.zeros((h,w),np.uint8)
    for px,py,pw,ph in protected:
        left,top=max(x,px),max(y,py)
        right,bottom=min(x+w,px+pw),min(y+h,py+ph)
        if right>left and bottom>top: output[top-y:bottom-y,left-x:right-x]=1
    return output


def drawn_art(pixels,letters,glyph,vertical):
    """Drawn pixels of a lettering box that are not its lettering. The lettering lies inside its box with a margin,
    so other ink that reaches the edge comes from a drawing outside, and ink close to it belongs to that drawing."""
    reach=int(np.clip(np.ceil(glyph*.2),3,24))
    def distance(mask): return cv2.distanceTransform(np.uint8(~mask),cv2.DIST_L2,cv2.DIST_MASK_PRECISE)
    from_letters=distance(letters)
    near=from_letters<=reach
    ring=~near&(from_letters<=2*reach)
    ground=np.median(pixels[ring],axis=0) if np.count_nonzero(ring)>=16 else np.full(3,255.)
    ink=np.abs(pixels-ground).max(axis=2)>DRAWN_STEP
    # A line across the whole box is a panel border or a page edge. It is set apart, or it would join every letter
    # that touches it into one shape.
    lines=np.zeros_like(ink)
    lines[ink.mean(axis=1)>=.9]=True
    lines[:,ink.mean(axis=0)>=.9]=True
    lines&=ink&~near
    count,labels,stats,_=cv2.connectedComponentsWithStats(np.uint8(ink&~near&~lines))
    # A letter the detector missed is no larger than the marked ones, is not a thin curve, and stands in their column,
    # or, in a box that is not upright, close to them in their row.
    def aligned(axis):
        held=np.concatenate(([0],np.cumsum(letters.any(axis=axis))))
        start,length=stats[:,axis],stats[:,axis+2]
        return held[start+length]-held[start]>=.5*length
    edges=np.flatnonzero(np.diff(np.concatenate(([False],letters.any(axis=0 if vertical else 1),[False]))))
    size=min(glyph,np.quantile(edges[1::2]-edges[::2],.75))
    lettered=aligned(0)
    if not vertical:
        close=np.zeros(count,bool);close[labels[from_letters<=2*size]]=True
        lettered|=aligned(1)&close
    lettered&=(stats[:,2:4].max(axis=1)<=1.2*size)&(stats[:,4]>=.15*stats[:,2]*stats[:,3])
    lettered[0]=False
    drawn=np.zeros(count,bool)
    drawn[np.concatenate((labels[0],labels[-1],labels[:,0],labels[:,-1]))]=True
    if lines.any(): drawn[labels[distance(lines)<=1.5]]=True
    drawn&=~lettered;drawn[0]=False
    if drawn.any():
        # One step only: a face's features stand free of its outline.
        drawn[labels[distance(drawn[labels])<=reach]]=True
        drawn&=~lettered;drawn[0]=False
    keep=drawn[labels]|lines
    if not keep.any(): return keep
    kept=(distance(keep)<=2)&~near&~lettered[labels]
    # The drawing behind the letters shows through where the detector missed a stroke. Such a scrap, no larger than a
    # letter and with letters on all four sides, goes with them, or the model paints a cloud around it.
    height,width=kept.shape
    _,pieces,boxes,_=cv2.connectedComponentsWithStats(np.uint8(kept))
    for piece,(x,y,w,h,_) in enumerate(boxes[1:],1):
        if (max(w,h)<=size and x>0 and y>0 and x+w<width and y+h<height
                and letters[y:y+h,:x].any() and letters[y:y+h,x+w:].any()
                and letters[:y,x:x+w].any() and letters[y+h:,x:x+w].any()):
            kept[pieces==piece]=False
    return kept


def segmentation_mask(image, probability, protected, scale):
    """Keep detector-supported lettering and bounded, colour-similar halo pixels."""
    from ownership import hysteresis
    support=hysteresis(probability)
    if support is None or support.shape!=image.shape[:2]: return None
    support[protected!=0]=0
    strong=(probability>=.70)&(support!=0)
    weak=(probability<.70)&(support!=0)
    if strong.any() and weak.any():
        from_strong=cv2.distanceTransform(np.uint8(~strong),cv2.DIST_L2,cv2.DIST_MASK_PRECISE)
        halo=min(float(np.percentile(from_strong[weak],90)),8.0/scale)
        distance,nearest=cv2.distanceTransformWithLabels(1-support,cv2.DIST_L2,cv2.DIST_MASK_5,
                                                          labelType=cv2.DIST_LABEL_PIXEL)
        locations=np.flatnonzero(support)
        lab=cv2.cvtColor(image.astype(np.float32)/255,cv2.COLOR_BGR2LAB)
        nearest_lab=lab.reshape(-1,3)[locations[np.maximum(nearest-1,0)]]
        difference=np.linalg.norm(lab-nearest_lab,axis=2)
        support[(distance<=halo)&(difference<=8)&(protected==0)]=1
    # The high-confidence core supplies the stroke measurement; the rest is
    # still part of the hole but must not inflate that measurement.
    support[(support!=0)&~strong]=4
    support[protected!=0]=5
    return support


@dataclass
class Plan:
    box: tuple
    context: tuple
    hole: np.ndarray
    alpha: np.ndarray
    kind: str
    tiles: tuple
    fallback: str | None
    tile_reason: str | None
    stroke: float | None
    working_stroke: float | None
    dilation: float
    mask_sha256: str

    def key(self,image,check=None):
        digest=hashlib.sha256(VERSION.encode('ascii'))
        x,y,_,_=self.context
        geometry=(self.context[2:],(self.box[0]-x,self.box[1]-y,*self.box[2:]),self.kind,
                  tuple((tx-x,ty-y,tw,th,ox-x,oy-y,ow,oh) for tx,ty,tw,th,ox,oy,ow,oh in self.tiles),
                  self.fallback,self.dilation,self.mask_sha256)
        digest.update(repr(geometry).encode('ascii'))
        digest_rows(digest,crop(image,self.context),check)
        return digest.hexdigest()

    def diagnostics(self,image,include_masks=False):
        result=dict(maskKind=self.kind,tileCount=len(self.tiles) if self.tiles else 1,
                    nativeTileCount=len(self.tiles),fallback=self.fallback,
                    contextBounds=list(self.context),version=VERSION,maskSha256=self.mask_sha256,
                    strokeP10=self.stroke,workingStrokeP10=self.working_stroke,dilation=self.dilation,
                    tileReason=self.tile_reason,
                    tiles=[list(tile[:4]) for tile in self.tiles])
        if include_masks:
            result['contextSha256']=context_digest(image,self.context)
            result['patchSourceSha256']=context_digest(image,self.box)
            result['holeBounds']=list(self.box)
            result['holePng']=base64.b64encode(cv2.imencode('.png',self.hole)[1]).decode('ascii')
        return result


def plan(image,box,protected=(),check=None,letters=None,glyph=0,vertical=True):
    """The whole lettering box is rebuilt, except what the detector's letters prove to be a drawing in it."""
    if check is not None: check()
    box,context=bounded_geometry(image,box)
    _,_,w,h=box
    if min(w,h)<2: return None
    hole=np.uint8(protection(box,protected)==0)*255
    if letters is not None and letters[:h,:w].any():
        hole[drawn_art(crop(image,box),letters[:h,:w],glyph,vertical)]=0
    if not hole.any(): return None
    alpha=np.float32(hole>0)
    digest=hashlib.sha256()
    digest_rows(digest,hole,check)
    digest_rows(digest,alpha,check)
    return Plan(box,context,hole,alpha,'rect',(),None,None,None,None,0.0,digest.hexdigest())


def glyph_plan(image,box,labels,rim_width=0,protected=(),check=None):
    """Native 512-pixel contexts, with output restricted to recovered glyphs."""
    if check is not None:check()
    if labels.shape!=(box[3],box[2]) or labels.dtype!=np.uint8 or labels.size>MAX_NATIVE_PIXELS:
        raise AllocationLimit('glyph-mask-dimensions')
    if not np.isfinite(rim_width) or rim_width<0 or rim_width>max(box[2:]):raise AllocationLimit('glyph-rim-width')
    radius=int(np.ceil(rim_width))+2
    x,y,w,h=box
    expanded=intersect((x-radius,y-radius,w+2*radius,h+2*radius),image.shape[1],image.shape[0])
    ex,ey,ew,eh=expanded
    hole=np.zeros((eh,ew),np.uint8);hole[y-ey:y-ey+h,x-ex:x-ex+w]=np.uint8((labels>0)&(labels<5))*255
    hole=cv2.dilate(hole,cv2.getStructuringElement(cv2.MORPH_ELLIPSE,(2*radius+1,2*radius+1)))
    hole[protection(expanded,protected)!=0]=0
    tiles=[]
    for oy in range(ey,ey+eh,256):
        for ox in range(ex,ex+ew,256):
            ow,oh=min(256,ex+ew-ox),min(256,ey+eh-oy)
            if not hole[oy-ey:oy-ey+oh,ox-ex:ox-ex+ow].any():continue
            tx=max(0,min(image.shape[1]-512,ox+(ow-512)//2));ty=max(0,min(image.shape[0]-512,oy+(oh-512)//2))
            tiles.append((tx,ty,min(512,image.shape[1]),min(512,image.shape[0]),ox,oy,ow,oh))
    if not tiles or len(tiles)>4:raise AllocationLimit('glyph-tile-budget')
    context=context_box(expanded,image.shape[1],image.shape[0])
    if context[2]*context[3]>MAX_NATIVE_PIXELS:raise AllocationLimit('glyph-context-budget')
    alpha=np.float32(hole>0)
    digest=hashlib.sha256();digest_rows(digest,hole,check);digest_rows(digest,alpha,check)
    return Plan(expanded,context,hole,alpha,'glyph',tuple(tiles),None,None,None,None,float(radius),digest.hexdigest())


def render(image,proposal,infer,check=None):
    """Rebuild the bounded context while preserving all protected pixels."""
    check=check or (lambda:None)
    if (proposal.box[2]*proposal.box[3]>MAX_NATIVE_PIXELS
            or proposal.context[2]*proposal.context[3]>MAX_NATIVE_PIXELS):
        raise AllocationLimit('native-context-budget')
    x,y,w,h=proposal.box
    if proposal.kind=='glyph' and proposal.tiles:
        rebuilt=crop(image,proposal.box).copy()
        for tx,ty,tw,th,ox,oy,ow,oh in proposal.tiles:
            mask=np.zeros((th,tw),np.uint8)
            left,top=max(x,tx),max(y,ty);right,bottom=min(x+w,tx+tw),min(y+h,ty+th)
            mask[top-ty:bottom-ty,left-tx:right-tx]=proposal.hole[top-y:bottom-y,left-x:right-x]
            check();result=infer(image[ty:ty+th,tx:tx+tw],mask);check()
            if result.shape!=(th,tw,3) or result.dtype!=np.uint8:raise ValueError('Invalid inpainting result.')
            np.copyto(rebuilt[oy-y:oy-y+oh,ox-x:ox-x+ow],result[oy-ty:oy-ty+oh,ox-tx:ox-tx+ow],
                      where=(proposal.hole[oy-y:oy-y+oh,ox-x:ox-x+ow]>0)[...,None])
        return x,y,rebuilt
    tx,ty,tw,th=proposal.context
    mask=np.zeros((th,tw),np.uint8)
    mask[y-ty:y-ty+h,x-tx:x-tx+w]=proposal.hole
    check()
    result=infer(image[ty:ty+th,tx:tx+tw],mask)
    check()
    if result.shape!=(th,tw,3) or result.dtype!=np.uint8: raise ValueError('Invalid inpainting result.')
    rebuilt=crop(image,proposal.box).copy()
    np.copyto(rebuilt,result[y-ty:y-ty+h,x-tx:x-tx+w],where=(proposal.hole>0)[...,None])
    check()
    return x,y,rebuilt


class MaskCache:
    """Encoded ownership is shared by reference; bounds count decoded pixels conservatively."""
    def __init__(self): self.entries=OrderedDict();self.pixels=0;self.encoded_chars=0
    def clear(self): self.entries.clear();self.pixels=0;self.encoded_chars=0
    def remember(self,image,region,ownership,protected=(),check=None,kind='glyph'):
        bounds=tuple(region['letteringBounds']); scale=ownership['scale']; png=ownership['png']
        if type(scale) is not int or scale<1 or not isinstance(png,str): return None
        shape=((bounds[3]+scale-1)//scale,(bounds[2]+scale-1)//scale)
        pixels=shape[0]*shape[1]
        if not png_header(png,shape): return None
        try: clipped,context=bounded_geometry(image,bounds)
        except AllocationLimit: return None
        if clipped!=bounds: return None
        identity=context_digest(image,context,check)
        core=tuple(region[key] for key in ('x','y','width','height'))
        relative=(tuple(core[i]-context[i] for i in (0,1))+core[2:],
                  (bounds[0]-context[0],bounds[1]-context[1],*bounds[2:]),context[2:],scale)
        digest=hashlib.sha256(VERSION.encode('ascii')+kind.encode('ascii')+repr(relative).encode('ascii')+identity.encode('ascii')+png.encode('ascii'))
        reference=digest.hexdigest()
        if reference in self.entries:
            self.entries.move_to_end(reference)
        else:
            if pixels>MAX_CACHED_PIXELS or len(png)>MAX_CACHED_PNG_TEXT: return None
            while self.entries and (len(self.entries)>=128 or self.pixels+pixels>MAX_CACHED_PIXELS
                                    or self.encoded_chars+len(png)>MAX_CACHED_PNG_TEXT):
                _,old=self.entries.popitem(last=False)
                self.pixels-=old[4]
                self.encoded_chars-=len(old[2])
            self.entries[reference]=(relative,identity,png,scale,pixels,kind)
            self.pixels+=pixels
            self.encoded_chars+=len(png)
        return reference
    def resolve(self,image,region,check=None):
        entry=self.entries.get(region.get('cleaningMaskRef'))
        if entry is None: return None
        relative,identity,png,scale,_,kind=entry
        bounds=tuple(region['letteringBounds'])
        try: clipped,context=bounded_geometry(image,bounds)
        except AllocationLimit: return None
        if clipped!=bounds: return None
        core=tuple(region[key] for key in ('x','y','width','height'))
        current=(tuple(core[i]-context[i] for i in (0,1))+core[2:],
                 (bounds[0]-context[0],bounds[1]-context[1],*bounds[2:]),context[2:],scale)
        if current!=relative or context_digest(image,context,check)!=identity: return None
        try:
            shape=((bounds[3]+scale-1)//scale,(bounds[2]+scale-1)//scale)
            if not png_header(png,shape): return None
            encoded=base64.b64decode(png,validate=True)
            if len(encoded)>MAX_PNG_BYTES: return None
            labels=cv2.imdecode(np.frombuffer(encoded,np.uint8),cv2.IMREAD_UNCHANGED)
            if (labels is None or labels.dtype!=np.uint8 or labels.shape!=shape
                    or labels.size>MAX_MASK_PIXELS or np.any(labels>5)): return None
            self.entries.move_to_end(region['cleaningMaskRef'])
            return labels,scale,kind
        except (ValueError,cv2.error): return None
