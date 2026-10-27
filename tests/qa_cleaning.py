"""Experimental mask planning and tiled rendering, used only by cleaning QA."""
import hashlib
import math
import cv2
import numpy as np
from cleaning import (Plan, bounded_geometry, protection, digest_rows, crop, AllocationLimit,
    MAX_MASK_PIXELS, MAX_NATIVE_PIXELS)

MAX_SIDE = 512
NATIVE_CONTEXT = 96
MAX_REGION_TILES = 4
MAX_VIEW_TILES = 8


def ridge_widths(layer):
    """T19 measurement convention: twice the Euclidean distance-transform ridge.

    Raster quantization is intentional: a one- or two-pixel bar measures 2 px;
    a three- or four-pixel bar measures 4 px. Never subtract a pixel from the
    specified radius convention to make the thin-stroke branch trigger earlier.
    """
    if not layer.any(): return np.empty(0,np.float32)
    distance=cv2.distanceTransform(np.pad(layer.astype(np.uint8),1),cv2.DIST_L2,cv2.DIST_MASK_PRECISE)[1:-1,1:-1]
    ridge=(distance>0)&(distance>=cv2.dilate(distance,np.ones((3,3),np.uint8)))
    return 2*distance[ridge]


def stroke_p10(fill):
    values=ridge_widths(fill)
    return float(np.percentile(values,10)) if values.size else None


def outline_width(labels):
    # Each hard layer's thickness is 2x median ridge, as in T19 measurement.
    # Two nested outlines contribute their combined outward thickness.
    total=0.0
    for label in (2,3):
        widths=ridge_widths(labels==label)
        if widths.size: total+=float(np.median(widths))
    return total


def native_tiles(hole,opaque,box,image_width,image_height):
    """Split at opaque glyph gaps while partitioning the complete feathered hole."""
    ys,xs=np.nonzero(hole)
    if not len(xs): return (), 'empty-hole'
    pieces=[(int(xs.min()),int(ys.min()),int(xs.max())+1,int(ys.max())+1)]
    useful=MAX_SIDE-2*NATIVE_CONTEXT
    while True:
        oversized=next((i for i,(x0,y0,x1,y1) in enumerate(pieces) if max(x1-x0,y1-y0)>useful),None)
        if oversized is None: break
        if len(pieces)>=MAX_REGION_TILES: return (), 'region-cap'
        x0,y0,x1,y1=pieces.pop(oversized)
        horizontal=x1-x0>=y1-y0
        segment=opaque[y0:y1,x0:x1]
        projection=np.any(segment,axis=0 if horizontal else 1)
        gaps=np.flatnonzero(~projection)
        occupied=np.flatnonzero(projection)
        if not len(occupied): return (), 'no-glyph-gap'
        gaps=gaps[(gaps>occupied[0])&(gaps<occupied[-1])]
        if not len(gaps): return (), 'no-glyph-gap'
        starts=np.r_[0,np.flatnonzero(np.diff(gaps)>1)+1]
        ends=np.r_[starts[1:]-1,len(gaps)-1]
        centers=(gaps[starts]+gaps[ends])//2
        split=int(centers[np.argmin(np.abs(centers-len(projection)/2))])
        raw=((x0,y0,x0+split,y1),(x0+split,y0,x1,y1)) if horizontal else ((x0,y0,x1,y0+split),(x0,y0+split,x1,y1))
        for ax,ay,bx,by in raw:
            py,px=np.nonzero(hole[ay:by,ax:bx])
            if len(px): pieces.append((ax+int(px.min()),ay+int(py.min()),ax+int(px.max())+1,ay+int(py.max())+1))
    tiles=[]
    for x0,y0,x1,y1 in sorted(pieces):
        x0+=box[0];x1+=box[0];y0+=box[1];y1+=box[1]
        if min(x0,y0,image_width-x1,image_height-y1)<NATIVE_CONTEXT:
            return (), 'edge-context'
        tw,th=min(MAX_SIDE,image_width),min(MAX_SIDE,image_height)
        left=min(max(0,(x0+x1-tw)//2),image_width-tw)
        top=min(max(0,(y0+y1-th)//2),image_height-th)
        tiles.append((left,top,tw,th,x0,y0,x1-x0,y1-y0))
    return tuple(tiles), None


def plan(image,box,labels=None,scale=1,protected=(),remaining_tiles=MAX_VIEW_TILES,measured_outline=None,check=None,mask_kind='glyph'):
    if check is not None: check()
    height,width=image.shape[:2]
    box,context=bounded_geometry(image,box)
    x,y,w,h=box
    if min(w,h)<2: return None
    protected_mask=protection(box,protected)
    kind='rect'; stroke=None; dilation=0.0
    if labels is not None and (labels.ndim!=2 or labels.dtype!=np.uint8 or labels.size>MAX_MASK_PIXELS
            or type(scale) is not int or scale<1 or labels.shape!=((h+scale-1)//scale,(w+scale-1)//scale)
            or np.any(labels>5)):
        labels=None
    if labels is None:
        hole=np.ones((h,w),np.uint8)*255
        alpha=np.ones((h,w),np.float32)
    else:
        # Index only the bounded output extent. Repeating by an untrusted stride
        # before slicing could otherwise allocate scale squared pixels.
        native=labels if scale==1 else labels[np.arange(h,dtype=np.int32)[:,None]//scale,
                                             np.arange(w,dtype=np.int32)[None,:]//scale]
        base=(native>=1)&(native<=4)
        if not base.any() and mask_kind!='seg': return plan(image,box,protected=protected,remaining_tiles=remaining_tiles,check=check)
        protected_mask|=(native==5).astype(np.uint8)
        base[protected_mask>0]=False
        if not base.any(): return None
        stroke=stroke_p10((native==1)&(protected_mask==0))
        measured=outline_width(native) if measured_outline is None else float(measured_outline)
        if not math.isfinite(measured) or measured<0: measured=0
        dilation=max(2.0,.25*measured)
        distance=cv2.distanceTransform((~base).astype(np.uint8),cv2.DIST_L2,cv2.DIST_MASK_PRECISE)
        # Euclidean disk dilation without a radius-squared kernel allocation.
        hole=np.uint8(distance<=dilation+2)*255
        alpha=np.clip((dilation+2-distance)/2,0,1).astype(np.float32)
        alpha[base]=1
        kind=mask_kind
    hole[protected_mask>0]=0
    alpha[(hole==0)|(protected_mask>0)]=0
    if not hole.any(): return None
    if check is not None: check()
    working=None if stroke is None else stroke*min(1,MAX_SIDE/max(context[2:]))
    tiles=();fallback=None;reason=None
    if kind in ('glyph','seg') and working is not None and working<2 and max(context[2:])>MAX_SIDE:
        tiles,reason=native_tiles(hole,alpha>=1,box,width,height)
        if not tiles:
            fallback='tile-budget' if reason=='region-cap' else 'tile-'+reason
        elif len(tiles)>remaining_tiles:
            tiles=();fallback='tile-budget';reason='view-cap'
    if tiles:
        left=min(context[0],min(tile[0] for tile in tiles))
        top=min(context[1],min(tile[1] for tile in tiles))
        right=max(context[0]+context[2],max(tile[0]+tile[2] for tile in tiles))
        bottom=max(context[1]+context[3],max(tile[1]+tile[3] for tile in tiles))
        context=(left,top,right-left,bottom-top)
        if context[2]*context[3]>MAX_NATIVE_PIXELS:
            raise AllocationLimit('native-context-budget')
    digest=hashlib.sha256()
    digest_rows(digest,hole,check)
    digest_rows(digest,alpha,check)
    return Plan(box,context,hole,alpha,kind,tiles,fallback,reason,stroke,working,dilation,digest.hexdigest())


def render(image,proposal,infer,check=None):
    """Every inference reads the original capture; blend only inside the final hole."""
    check=check or (lambda:None)
    if (proposal.box[2]*proposal.box[3]>MAX_NATIVE_PIXELS
            or proposal.context[2]*proposal.context[3]>MAX_NATIVE_PIXELS):
        raise AllocationLimit('native-context-budget')
    x,y,w,h=proposal.box
    rebuilt=crop(image,proposal.box).copy()
    tiles=proposal.tiles or ((*proposal.context,*proposal.box),)
    for tx,ty,tw,th,ox,oy,ow,oh in tiles:
        check()
        mask=np.zeros((th,tw),np.uint8)
        local=proposal.hole[oy-y:oy-y+oh,ox-x:ox-x+ow]
        left,top=max(tx,x),max(ty,y)
        right,bottom=min(tx+tw,x+w),min(ty+th,y+h)
        if right>left and bottom>top:
            mask[top-ty:bottom-ty,left-tx:right-tx]=proposal.hole[top-y:bottom-y,left-x:right-x]
        result=infer(image[ty:ty+th,tx:tx+tw],mask)
        check()
        if result.shape!=(th,tw,3) or result.dtype!=np.uint8: raise ValueError('Invalid inpainting result.')
        target=rebuilt[oy-y:oy-y+oh,ox-x:ox-x+ow]
        np.copyto(target,result[oy-ty:oy-ty+oh,ox-tx:ox-tx+ow],where=(local>0)[...,None])
    original=crop(image,proposal.box)
    # Bound composite temporaries independently of the complete patch plane.
    for top in range(0,h,128):
        check()
        alpha=proposal.alpha[top:top+128,...,None]
        blended=rebuilt[top:top+128].astype(np.float32)
        blended*=alpha
        blended+=original[top:top+128].astype(np.float32)*(1-alpha)
        np.rint(blended,out=blended);np.clip(blended,0,255,out=blended)
        rebuilt[top:top+128]=blended
    np.copyto(rebuilt,original,where=(proposal.hole==0)[...,None])
    check()
    return x,y,rebuilt


