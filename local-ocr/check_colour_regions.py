"""Colour-line alignment through the production recognition boundary."""
from types import SimpleNamespace
import cv2
import numpy as np
import worker
import lettering


def check():
    page=np.full((240,240,3),255,np.uint8)
    reads=['あいうえ','かきくけ','さしすせ']
    for column,x in enumerate((160,100,40)):
        for y in (30,70,110,150):
            cv2.rectangle(page,(x,y),(x+25,y+29),(70,70,220) if column==1 else (0,0,0),-1)
    region=dict(x=35,y=25,width=155,height=160,vertical=True)
    class Recognizer:
        def recognize(self,crops):
            return [''.join(reads)] if len(crops)==1 else reads
    # The production styling path requests ownership; the mask provider is independent of line alignment.
    original=worker.attach_ownership
    try:
        worker.attach_ownership=lambda image,regions,candidates,detector,used,*args,**kwargs:used
        result=worker.process_image(page,'ja',None,SimpleNamespace(detect=lambda _,**kw: [region.copy()]),Recognizer,ownership=True)
    finally:worker.attach_ownership=original
    item,=result['regions']
    assert [line['text'] for line in item.get('accentLines',[])]==reads, 'Coloured balloon columns need aligned source spans'
    assert item['text']==''.join(reads), 'Accent alignment must not rewrite recognition'
    assert all(line['vertical'] for line in item['accentLines'])
    assert [line['bounds'][0] for line in item['accentLines']]==sorted((line['bounds'][0] for line in item['accentLines']),reverse=True)
    plain=cv2.cvtColor(cv2.cvtColor(page,cv2.COLOR_BGR2GRAY),cv2.COLOR_GRAY2BGR)
    assert worker.colour_accent_lines(plain,item,SimpleNamespace(recognize=lambda _: (_ for _ in ()).throw(AssertionError('Uncoloured dialogue must not reread')))) is None
    assert worker.colour_accent_lines(page,item,SimpleNamespace(recognize=lambda _: ['別の文章']*3)) is None
    print('PASS: coloured balloon columns retain the whole recognition and aligned accent spans')


def check_title():
    page=np.full((160,520,3),100,np.uint8)
    page[35:120,25:490]=(120,60,240)
    for x in (40,100):cv2.putText(page,'H',(x,102),cv2.FONT_HERSHEY_SIMPLEX,2,(80,240,250),5,cv2.LINE_8)
    cv2.putText(page,'TEST',(180,102),cv2.FONT_HERSHEY_SIMPLEX,2,(255,255,255),5,cv2.LINE_8)
    result=lettering.recover(page,(35,50,340,60),(35,50,340,60),50,[80,240,250],None)
    assert result is not None and result['bounds'][0]+result['bounds'][2]>280, 'A mixed-colour title must recover the secondary core, not translate half the words'
    x,y,w,h=result['bounds']
    assert np.any((result['core']>0)&np.all(page[y:y+h,x:x+w]==255,axis=2)), 'White cores on the shared coloured rim belong to the same lettering'
    assert lettering.covers_source_span(dict(bounds=[48,70,402,50],vertical=False,glyphHeight=80),(50,60,400,80))
    assert not lettering.covers_source_span(dict(bounds=[48,70,202,50],vertical=False,glyphHeight=80),(50,60,400,80)), 'A coloured prefix cannot replace a title whose secondary-colour suffix was omitted'
    assert lettering.covers_source_span(dict(bounds=[70,48,50,402],vertical=True,glyphHeight=80),(60,50,80,400))
    print('PASS: mixed-colour lettering retains every core over a common coloured ground')

def check_siblings():
    page=np.full((420,600,3),100,np.uint8)
    for y in (90,300):
        for x in (100,160,220,280,340):cv2.putText(page,'H',(x,y),cv2.FONT_HERSHEY_SIMPLEX,2,(80,240,250),5,cv2.LINE_8)
    seed=dict(x=95,y=43,width=300,height=54,vertical=False)
    added=lettering.sibling_boxes(page,[seed])
    assert len(added)==1 and added[0]['y']>200, 'A proven coloured row must recover a missed sibling with the same glyph scale and stroke'
    assert lettering.sibling_boxes(page,[seed,*added])==[], 'Already detected rows must not be duplicated'
    assert lettering.sibling_boxes(cv2.cvtColor(cv2.cvtColor(page,cv2.COLOR_BGR2GRAY),cv2.COLOR_GRAY2BGR),[seed])==[]
    print('PASS: bounded same-colour sibling recovery, duplicate and monochrome guards')


if __name__=='__main__':
    import sys
    check_siblings() if '--siblings' in sys.argv else check_title() if '--title' in sys.argv else check()
