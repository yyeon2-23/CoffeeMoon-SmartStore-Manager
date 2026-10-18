(element) => {
  const one = (selector) => {
    const nodes = element.querySelectorAll(selector);
    if (nodes.length !== 1) throw new Error('상세 필드 불일치: ' + selector);
    return nodes[0];
  };
  const heading = one('.emphasis-box-border-thick > .table-cell:first-child').textContent;
  const id = heading.match(/리뷰\s*글번호\s*(\d+)/)?.[1];
  const date = one('.txt-area .pull-right').textContent.match(/\d{4}\.\d{2}\.\d{2}/)?.[0];
  const editor = one('textarea');
  const visibleButtons = [...element.querySelectorAll('button')].filter(b => b.getClientRects().length);
  const buttons = visibleButtons.map(b => b.innerText.trim());
  if (!id || !date) throw new Error('리뷰번호 또는 날짜를 확인하지 못했습니다.');
  return {
    id, created_at: date,
    rating: Number(one('.txt-area strong').textContent),
    product: one('.ellipsis-3-line a').textContent.trim(),
    text: one('.txt-detail').innerText.trim(),
    related_text: element.querySelector('span[ng-bind-html="vm.data.parentReviewContent"]')?.textContent.trim() || '',
    reply: editor.value,
    images: [...element.querySelectorAll('img')].map(e => e.currentSrc || e.src).filter(Boolean),
    position: element.querySelector('.dark-gray-box > span')?.textContent.trim(),
    can_create: buttons.includes('답글 등록'),
    can_modify: buttons.includes('답글 수정'),
    can_next: visibleButtons.some(b => b.innerText.trim() === '다음 리뷰' && !b.disabled)
  };
}
