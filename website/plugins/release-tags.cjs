module.exports = function releaseTags() {
  return {
    name: 'release-tags',
    allContentLoaded({allContent, actions}) {
      const {blogTags} = allContent['docusaurus-plugin-content-blog'].default;
      actions.setGlobalData(Object.values(blogTags)
        .filter(tag => !tag.unlisted && tag.items.length > 0)
        .map(tag => ({label: tag.label, permalink: tag.permalink, count: tag.items.length})));
    },
  };
};
